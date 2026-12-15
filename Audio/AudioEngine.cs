using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SyncCast.Models;

namespace SyncCast.Audio;

public delegate void AudioFrameHandler(ReadOnlySpan<float> stereo48k, bool isSyncPulse, long serverTimestampUs);

/// <summary>
/// High-precision 48 kHz Stereo Audio Acquisition &amp; Synthesis Engine.
/// Captures Windows system audio via native WASAPI Loopback (with silent keep-alive render pump)
/// or synthesizes phase-locked test / lip-sync calibration signals.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int FrameSamples = 960; // 20 ms at 48 kHz
    public const int Channels = 2;

    private static readonly long ClockStartTicks = Stopwatch.GetTimestamp();
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    public static long GetServerClockUs() =>
        (long)((Stopwatch.GetTimestamp() - ClockStartTicks) * TicksToUs);

    private readonly object _configLock = new();
    private readonly float[] _waveformPreview = new float[96];
    private readonly object _meterLock = new();

    private volatile bool _isStreaming = true;
    private volatile AudioSourceMode _sourceMode = AudioSourceMode.WasapiLoopback;
    private string? _selectedDeviceId;
    private double _masterGain = 1.0;
    private volatile bool _syncPulseOverlay = false;

    private string _activeDeviceName = "Varsayılan Çıkış";
    private string _activeDeviceId = "";
    private int _nativeSampleRate = 48000;
    private int _nativeChannels = 2;
    private string _captureStatus = "Başlatılıyor";

    private double _peakL, _peakR, _rmsL, _rmsR;

    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _reconfigureSignal = new(false);
    private volatile bool _reconfigureRequested;
    private Thread? _workerThread;
    private bool _disposed;

    public event AudioFrameHandler? FrameReady;
    public event Action<string?>? ActiveCaptureDeviceChanged;

    public bool IsStreaming => _isStreaming;
    public AudioSourceMode SourceMode => _sourceMode;
    public string? SelectedDeviceId => _selectedDeviceId;
    public string ActiveCaptureDeviceName => _activeDeviceName;
    public string ActiveCaptureDeviceId => _activeDeviceId;
    public int CaptureNativeRate => _nativeSampleRate;
    public int CaptureNativeChannels => _nativeChannels;
    public string CaptureStatus => _captureStatus;
    public double MasterGain => Volatile.Read(ref _masterGain);
    public bool SyncPulseOverlay => _syncPulseOverlay;

    public void Start()
    {
        if (_workerThread != null) return;
        _workerThread = new Thread(EngineLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "SyncCast-AudioEngine"
        };
        _workerThread.Start();
    }

    public void Configure(
        AudioSourceMode? sourceMode = null,
        string? captureDeviceId = null,
        bool updateCaptureDevice = false,
        double? masterGain = null,
        bool? syncPulseOverlay = null,
        bool? isStreaming = null)
    {
        bool needRestart = false;

        lock (_configLock)
        {
            if (sourceMode.HasValue && sourceMode.Value != _sourceMode)
            {
                _sourceMode = sourceMode.Value;
                needRestart = true;
            }

            if (updateCaptureDevice && !string.Equals(captureDeviceId, _selectedDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                _selectedDeviceId = string.IsNullOrWhiteSpace(captureDeviceId) ? null : captureDeviceId;
                needRestart = true;
            }

            if (masterGain.HasValue)
            {
                Volatile.Write(ref _masterGain, Math.Clamp(masterGain.Value, 0.0, 2.5));
            }

            if (syncPulseOverlay.HasValue)
            {
                _syncPulseOverlay = syncPulseOverlay.Value;
            }

            if (isStreaming.HasValue)
            {
                _isStreaming = isStreaming.Value;
            }
        }

        if (needRestart)
        {
            _reconfigureRequested = true;
            _reconfigureSignal.Set();
        }
    }

    public (double peakL, double peakR, double rmsL, double rmsR, float[] waveform) GetMeterSnapshot()
    {
        lock (_meterLock)
        {
            var copy = new float[_waveformPreview.Length];
            Array.Copy(_waveformPreview, copy, copy.Length);
            return (_peakL, _peakR, _rmsL, _rmsR, copy);
        }
    }

    private void EngineLoop()
    {
        int coHr = OperatingSystem.IsWindows()
            ? WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED)
            : -1;
        bool shouldUninit = coHr == 0 || coHr == 1;

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                _reconfigureRequested = false;
                var mode = _sourceMode;

                if (mode == AudioSourceMode.WasapiLoopback && OperatingSystem.IsWindows())
                {
                    RunWasapiLoopbackLoop();
                }
                else
                {
                    RunSyntheticLoop(mode);
                }

                if (!_cts.IsCancellationRequested && !_reconfigureRequested)
                {
                    _reconfigureSignal.WaitOne(400);
                }
            }
        }
        finally
        {
            if (shouldUninit && OperatingSystem.IsWindows()) WasapiInterop.CoUninitialize();
        }
    }

    [SupportedOSPlatform("windows")]
    private unsafe void RunWasapiLoopbackLoop()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? captureAudioClient = null;
        IAudioCaptureClient? captureClient = null;
        IAudioClient? keepAliveClient = null;
        IAudioRenderClient? keepAliveRender = null;
        IntPtr captureFmtPtr = IntPtr.Zero;
        IntPtr keepAliveFmtPtr = IntPtr.Zero;

        try
        {
            enumerator = WasapiInterop.CreateDeviceEnumerator();
            string? targetId;
            lock (_configLock) { targetId = _selectedDeviceId; }

            int hr;
            if (!string.IsNullOrEmpty(targetId))
            {
                hr = enumerator.GetDevice(targetId, out device);
                if (hr < 0 || device == null)
                {
                    hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
                }
            }
            else
            {
                hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
            }

            if (hr < 0 || device == null)
            {
                _captureStatus = "Aktif Windows ses çıkışı bulunamadı (Demo/Test modunu kullanabilirsiniz)";
                _activeDeviceName = "Cihaz Yok";
                _activeDeviceId = "";
                ActiveCaptureDeviceChanged?.Invoke(null);
                _reconfigureSignal.WaitOne(1500);
                return;
            }

            device.GetId(out var resolvedId);
            string friendlyName = WasapiInterop.GetDeviceFriendlyName(device);
            _activeDeviceId = resolvedId ?? "";
            _activeDeviceName = friendlyName;
            ActiveCaptureDeviceChanged?.Invoke(_activeDeviceId);

            // 1) Start silent render keep-alive pump so Windows audio engine continuously clocks loopback
            var iidAudioClient = WasapiInterop.IID_IAudioClient;
            if (device.Activate(ref iidAudioClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var kaObj) >= 0 &&
                kaObj is IAudioClient kaClient)
            {
                keepAliveClient = kaClient;
                if (keepAliveClient.GetMixFormat(out keepAliveFmtPtr) >= 0 && keepAliveFmtPtr != IntPtr.Zero)
                {
                    if (keepAliveClient.Initialize(AudioClientShareMode.Shared, 0, 1_000_000, 0, keepAliveFmtPtr, IntPtr.Zero) >= 0)
                    {
                        var iidRender = WasapiInterop.IID_IAudioRenderClient;
                        if (keepAliveClient.GetService(ref iidRender, out var krObj) >= 0 && krObj is IAudioRenderClient kr)
                        {
                            keepAliveRender = kr;
                            keepAliveClient.GetBufferSize(out uint kaBufFrames);
                            if (keepAliveRender.GetBuffer(kaBufFrames, out _) >= 0)
                                keepAliveRender.ReleaseBuffer(kaBufFrames, WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT);
                            keepAliveClient.Start();
                        }
                    }
                }
            }

            // 2) Activate WASAPI Loopback capture client on the same render endpoint
            if (device.Activate(ref iidAudioClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var capObj) < 0 ||
                capObj is not IAudioClient capClient)
            {
                _captureStatus = "WASAPI yakalama istemcisi açılamadı";
                return;
            }
            captureAudioClient = capClient;

            if (captureAudioClient.GetMixFormat(out captureFmtPtr) < 0 || captureFmtPtr == IntPtr.Zero)
            {
                _captureStatus = "Ses formatı alınamadı";
                return;
            }

            var fmt = WasapiInterop.ParseWaveFormat(captureFmtPtr);
            _nativeSampleRate = fmt.SampleRate;
            _nativeChannels = fmt.Channels;

            long hnsBufferDuration = 400_000; // 40ms loopback ring
            hr = captureAudioClient.Initialize(
                AudioClientShareMode.Shared,
                WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                hnsBufferDuration,
                0,
                captureFmtPtr,
                IntPtr.Zero);

            if (hr < 0)
            {
                _captureStatus = $"WASAPI Loopback Init hatası (0x{hr:X8})";
                return;
            }

            var iidCapture = WasapiInterop.IID_IAudioCaptureClient;
            if (captureAudioClient.GetService(ref iidCapture, out var ccObj) < 0 ||
                ccObj is not IAudioCaptureClient cc)
            {
                _captureStatus = "IAudioCaptureClient alınamadı";
                return;
            }
            captureClient = cc;

            if (captureAudioClient.Start() < 0)
            {
                _captureStatus = "WASAPI başlatılamadı";
                return;
            }

            _captureStatus = $"WASAPI Loopback Aktif ({fmt.SampleRate} Hz, {fmt.Channels}ch)";

            // Resampling & frame accumulation state
            float[] frameOut = new float[FrameSamples * Channels];
            int outFilledFrames = 0;

            double resampleRatio = (double)fmt.SampleRate / TargetSampleRate;
            double srcPos = 0.0;
            float prevL = 0f, prevR = 0f;
            float[] stereoChunk = new float[8192 * 2];

            uint kaBufferSize = 0;
            keepAliveClient?.GetBufferSize(out kaBufferSize);

            long lastEmitUs = GetServerClockUs();

            while (!_cts.IsCancellationRequested && !_reconfigureRequested)
            {
                // Top up silent keep-alive buffer so Windows keeps pumping packets
                if (keepAliveClient != null && keepAliveRender != null && kaBufferSize > 0)
                {
                    if (keepAliveClient.GetCurrentPadding(out uint kaPad) >= 0)
                    {
                        uint kaFree = kaBufferSize - kaPad;
                        if (kaFree > kaBufferSize / 3 && keepAliveRender.GetBuffer(kaFree, out _) >= 0)
                        {
                            keepAliveRender.ReleaseBuffer(kaFree, WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT);
                        }
                    }
                }

                hr = captureClient.GetNextPacketSize(out uint packetFrames);
                if (hr == WasapiInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    _captureStatus = "Ses cihazı değişti, yeniden bağlanılıyor...";
                    break;
                }
                if (hr < 0) break;

                if (packetFrames == 0)
                {
                    // Fallback heartbeat silence if driver stalls > 45ms
                    long nowUs = GetServerClockUs();
                    if (nowUs - lastEmitUs > 45_000)
                    {
                        Array.Clear(frameOut);
                        EmitCanonicalFrame(frameOut, nowUs);
                        lastEmitUs = nowUs;
                    }
                    Thread.Sleep(3);
                    continue;
                }

                while (packetFrames > 0 && !_cts.IsCancellationRequested && !_reconfigureRequested)
                {
                    hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hr == WasapiInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                    {
                        _captureStatus = "Ses cihazı değişti, yeniden bağlanılıyor...";
                        packetFrames = 0;
                        goto EndCaptureLoop;
                    }
                    if (hr < 0)
                    {
                        packetFrames = 0;
                        goto EndCaptureLoop;
                    }

                    try
                    {
                        int nFrames = (int)numFrames;
                        if (stereoChunk.Length < nFrames * 2)
                            stereoChunk = new float[nFrames * 2];

                        bool isSilent = (flags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                        if (isSilent)
                        {
                            Array.Clear(stereoChunk, 0, nFrames * 2);
                        }
                        else
                        {
                            DecodeToStereoFloat(dataPtr, nFrames, fmt, stereoChunk);
                        }

                        // Resample (or 1:1 copy if 48kHz) into exact 960-sample canonical frames
                        if (fmt.SampleRate == TargetSampleRate)
                        {
                            int srcIdx = 0;
                            while (srcIdx < nFrames)
                            {
                                int take = Math.Min(nFrames - srcIdx, FrameSamples - outFilledFrames);
                                Array.Copy(stereoChunk, srcIdx * 2, frameOut, outFilledFrames * 2, take * 2);
                                srcIdx += take;
                                outFilledFrames += take;

                                if (outFilledFrames == FrameSamples)
                                {
                                    lastEmitUs = GetServerClockUs();
                                    EmitCanonicalFrame(frameOut, lastEmitUs);
                                    outFilledFrames = 0;
                                }
                            }
                        }
                        else
                        {
                            // Continuous linear resampler across packet boundaries
                            while (srcPos < nFrames)
                            {
                                int idx = (int)Math.Floor(srcPos);
                                double frac = srcPos - idx;

                                float l0, r0, l1, r1;
                                if (idx < 0)
                                {
                                    l0 = prevL; r0 = prevR;
                                    l1 = stereoChunk[0]; r1 = stereoChunk[1];
                                }
                                else if (idx >= nFrames - 1)
                                {
                                    l0 = stereoChunk[(nFrames - 1) * 2];
                                    r0 = stereoChunk[(nFrames - 1) * 2 + 1];
                                    l1 = l0; r1 = r0;
                                }
                                else
                                {
                                    l0 = stereoChunk[idx * 2];
                                    r0 = stereoChunk[idx * 2 + 1];
                                    l1 = stereoChunk[(idx + 1) * 2];
                                    r1 = stereoChunk[(idx + 1) * 2 + 1];
                                }

                                frameOut[outFilledFrames * 2] = (float)(l0 + (l1 - l0) * frac);
                                frameOut[outFilledFrames * 2 + 1] = (float)(r0 + (r1 - r0) * frac);
                                outFilledFrames++;
                                srcPos += resampleRatio;

                                if (outFilledFrames == FrameSamples)
                                {
                                    lastEmitUs = GetServerClockUs();
                                    EmitCanonicalFrame(frameOut, lastEmitUs);
                                    outFilledFrames = 0;
                                }
                            }

                            if (nFrames > 0)
                            {
                                prevL = stereoChunk[(nFrames - 1) * 2];
                                prevR = stereoChunk[(nFrames - 1) * 2 + 1];
                                srcPos -= nFrames;
                            }
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }

                    hr = captureClient.GetNextPacketSize(out packetFrames);
                    if (hr < 0) break;
                }
            }

        EndCaptureLoop:
            captureAudioClient.Stop();
            keepAliveClient?.Stop();
        }
        catch (Exception ex)
        {
            _captureStatus = $"WASAPI Hatası: {ex.Message}";
        }
        finally
        {
            if (captureFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(captureFmtPtr);
            if (keepAliveFmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(keepAliveFmtPtr);
            if (captureClient != null) Marshal.ReleaseComObject(captureClient);
            if (captureAudioClient != null) Marshal.ReleaseComObject(captureAudioClient);
            if (keepAliveRender != null) Marshal.ReleaseComObject(keepAliveRender);
            if (keepAliveClient != null) Marshal.ReleaseComObject(keepAliveClient);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private void RunSyntheticLoop(AudioSourceMode mode)
    {
        _activeDeviceId = "";
        ActiveCaptureDeviceChanged?.Invoke(null);
        _nativeSampleRate = TargetSampleRate;
        _nativeChannels = 2;
        _activeDeviceName = mode == AudioSourceMode.SyncCalibration
            ? "Dahili Senkron Kalibrasyon Üreteci"
            : "Dahili Stereo Test Sentezleyici";
        _captureStatus = mode == AudioSourceMode.SyncCalibration
            ? "Senkron Kalibrasyon Aktif (1 Hz Hassas Tık)"
            : "Stereo Test Sinyali Aktif (48 kHz)";

        float[] frame = new float[FrameSamples * Channels];
        double[] chordFreqs = { 261.63, 329.63, 392.00, 493.88, 587.33 }; // Cmaj9
        long sampleCounter = 0;

        long nextTickUs = GetServerClockUs();
        const long framePeriodUs = 20_000; // exact 20ms

        while (!_cts.IsCancellationRequested && !_reconfigureRequested)
        {
            long nowUs = GetServerClockUs();
            long waitUs = nextTickUs - nowUs;
            if (waitUs > 2000)
            {
                Thread.Sleep((int)(waitUs / 1000) - 1);
                continue;
            }
            if (waitUs > 0)
            {
                Thread.SpinWait(200);
                continue;
            }
            if (waitUs < -100_000)
            {
                nextTickUs = nowUs;
            }

            if (mode == AudioSourceMode.DemoSynth)
            {
                for (int i = 0; i < FrameSamples; i++)
                {
                    double t = (sampleCounter + i) / (double)TargetSampleRate;
                    // Gentle warm chord pad
                    double pad = 0.0;
                    for (int k = 0; k < chordFreqs.Length; k++)
                    {
                        double lfo = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * (0.15 + k * 0.07) * t);
                        pad += Math.Sin(2.0 * Math.PI * chordFreqs[k] * t) * lfo;
                    }
                    pad *= 0.06;

                    // Stereo L/R ping every 2 seconds (alternating left & right ear)
                    double beatPhase = t % 2.0;
                    double ping = 0.0;
                    double panL = 1.0, panR = 1.0;
                    if (beatPhase < 0.25)
                    {
                        double env = Math.Sin(Math.PI * (beatPhase / 0.25)) * Math.Exp(-beatPhase * 12.0);
                        bool isLeft = ((int)(t / 2.0) % 2) == 0;
                        double pingFreq = isLeft ? 659.25 : 880.0; // E5 left, A5 right
                        ping = Math.Sin(2.0 * Math.PI * pingFreq * beatPhase) * env * 0.32;
                        panL = isLeft ? 1.0 : 0.12;
                        panR = isLeft ? 0.12 : 1.0;
                    }

                    frame[i * 2] = (float)(pad + ping * panL);
                    frame[i * 2 + 1] = (float)(pad + ping * panR);
                }
                sampleCounter += FrameSamples;
            }
            else
            {
                Array.Clear(frame);
            }

            EmitCanonicalFrame(frame, nextTickUs, forceSyncPulse: mode == AudioSourceMode.SyncCalibration);
            nextTickUs += framePeriodUs;
        }
    }

    private void EmitCanonicalFrame(float[] frame, long timestampUs, bool forceSyncPulse = false)
    {
        double gain = Volatile.Read(ref _masterGain);
        bool injectSyncClick = forceSyncPulse || _syncPulseOverlay;
        bool isPulseFrame = false;

        // Inject crisp 1 kHz Hann-windowed calibration click aligned precisely to server second boundary
        long phaseUs = timestampUs % 1_000_000;
        if (injectSyncClick && phaseUs < 20_000)
        {
            isPulseFrame = true;
            const int clickSamples = 720; // 15 ms crisp click
            int offsetSamples = Math.Clamp((int)(phaseUs * TargetSampleRate / 1_000_000), 0, FrameSamples - 1);
            for (int i = 0; i < clickSamples && (offsetSamples + i) < FrameSamples; i++)
            {
                double win = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (clickSamples - 1)));
                float click = (float)(Math.Sin(2.0 * Math.PI * 1000.0 * i / TargetSampleRate) * win * 0.65);
                int idx = (offsetSamples + i) * 2;
                frame[idx] = Math.Clamp(frame[idx] + click, -1f, 1f);
                frame[idx + 1] = Math.Clamp(frame[idx + 1] + click, -1f, 1f);
            }
        }

        // Apply master gain + soft limiter + compute live audio meters
        double peakL = 0, peakR = 0, sumSqL = 0, sumSqR = 0;
        for (int i = 0; i < FrameSamples; i++)
        {
            float l = (float)(frame[i * 2] * gain);
            float r = (float)(frame[i * 2 + 1] * gain);

            if (MathF.Abs(l) > 0.98f) l = MathF.Tanh(l);
            if (MathF.Abs(r) > 0.98f) r = MathF.Tanh(r);

            frame[i * 2] = l;
            frame[i * 2 + 1] = r;

            double al = Math.Abs(l);
            double ar = Math.Abs(r);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
            sumSqL += l * l;
            sumSqR += r * r;
        }

        double rmsL = Math.Sqrt(sumSqL / FrameSamples);
        double rmsR = Math.Sqrt(sumSqR / FrameSamples);

        lock (_meterLock)
        {
            _peakL = peakL;
            _peakR = peakR;
            _rmsL = rmsL;
            _rmsR = rmsR;

            int step = FrameSamples / _waveformPreview.Length;
            for (int w = 0; w < _waveformPreview.Length; w++)
            {
                int idx = w * step * 2;
                _waveformPreview[w] = (frame[idx] + frame[idx + 1]) * 0.5f;
            }
        }

        if (_isStreaming)
        {
            FrameReady?.Invoke(frame, isPulseFrame, timestampUs);
        }
    }

    private static unsafe void DecodeToStereoFloat(IntPtr dataPtr, int frames, ParsedWaveFormat fmt, float[] destStereo)
    {
        int ch = Math.Max(1, fmt.Channels);
        if (fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            float* src = (float*)dataPtr;
            for (int f = 0; f < frames; f++)
            {
                int b = f * ch;
                DownmixSample(src, b, ch, out float l, out float r);
                destStereo[f * 2] = l;
                destStereo[f * 2 + 1] = r;
            }
        }
        else if (fmt.IsPcm && fmt.BitsPerSample == 16)
        {
            short* src = (short*)dataPtr;
            const float inv = 1f / 32768f;
            for (int f = 0; f < frames; f++)
            {
                int b = f * ch;
                float l = src[b] * inv;
                float r = ch > 1 ? src[b + 1] * inv : l;
                destStereo[f * 2] = l;
                destStereo[f * 2 + 1] = r;
            }
        }
        else if (fmt.IsPcm && fmt.BitsPerSample == 24)
        {
            byte* src = (byte*)dataPtr;
            const float inv = 1f / 8388608f;
            for (int f = 0; f < frames; f++)
            {
                int b = f * ch * 3;
                float l = ReadInt24(src + b) * inv;
                float r = ch > 1 ? ReadInt24(src + b + 3) * inv : l;
                destStereo[f * 2] = l;
                destStereo[f * 2 + 1] = r;
            }
        }
        else if (fmt.IsPcm && fmt.BitsPerSample == 32)
        {
            int* src = (int*)dataPtr;
            const float inv = 1f / 2147483648f;
            for (int f = 0; f < frames; f++)
            {
                int b = f * ch;
                float l = src[b] * inv;
                float r = ch > 1 ? src[b + 1] * inv : l;
                destStereo[f * 2] = l;
                destStereo[f * 2 + 1] = r;
            }
        }
        else
        {
            Array.Clear(destStereo, 0, frames * 2);
        }
    }

    private static unsafe void DownmixSample(float* src, int baseIdx, int ch, out float l, out float r)
    {
        if (ch == 1)
        {
            l = r = src[baseIdx];
            return;
        }
        l = src[baseIdx];
        r = src[baseIdx + 1];
        if (ch >= 6) // 5.1 / 7.1 standard layout: FL, FR, FC, LFE, BL, BR
        {
            float center = src[baseIdx + 2] * 0.707f;
            float bl = src[baseIdx + 4] * 0.5f;
            float br = src[baseIdx + 5] * 0.5f;
            l = Math.Clamp(l + center + bl, -1f, 1f);
            r = Math.Clamp(r + center + br, -1f, 1f);
        }
    }

    private static unsafe int ReadInt24(byte* p)
    {
        int val = p[0] | (p[1] << 8) | (p[2] << 16);
        if ((val & 0x800000) != 0) val |= unchecked((int)0xFF000000);
        return val;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _reconfigureSignal.Set();
        try { _workerThread?.Join(1000); } catch { }
        _reconfigureSignal.Dispose();
        _cts.Dispose();
    }
}
