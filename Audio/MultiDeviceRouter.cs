using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SyncCast.Models;

namespace SyncCast.Audio;

/// <summary>
/// Engine 2: Direct Windows Multi-Output WASAPI Audio Router.
/// Routes captured 48 kHz stereo audio simultaneously to additional local output devices
/// (e.g. wired + Bluetooth, or multiple USB Bluetooth dongles) with per-device delay buffer,
/// independent gain, and PI-controlled adaptive resampling for clock-drift immunity.
/// </summary>
public sealed class MultiDeviceRouter : IDisposable
{
    private readonly ConcurrentDictionary<string, RoutedDeviceWorker> _workers = new(StringComparer.OrdinalIgnoreCase);
    private string? _excludedCaptureDeviceId;
    private volatile bool _disposed;

    public void SetExcludedCaptureDevice(string? captureDeviceId)
    {
        _excludedCaptureDeviceId = captureDeviceId;
        if (!string.IsNullOrEmpty(captureDeviceId) && _workers.TryGetValue(captureDeviceId, out var worker))
        {
            // Prevent acoustic/digital feedback loop into the same device being captured
            worker.SetEnabled(false);
        }
    }

    public void SyncDeviceList(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var activeIds = new HashSet<string>(devices.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);

        foreach (var dev in devices)
        {
            _workers.AddOrUpdate(
                dev.Id,
                id => new RoutedDeviceWorker(id, dev.Name),
                (_, existing) =>
                {
                    existing.UpdateName(dev.Name);
                    return existing;
                });
        }

        foreach (var kvp in _workers)
        {
            if (!activeIds.Contains(kvp.Key))
            {
                if (_workers.TryRemove(kvp.Key, out var removed))
                    removed.Dispose();
            }
        }
    }

    public bool UpdateOutput(RouteOutputUpdateRequest req, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(req.DeviceId))
        {
            error = "Geçersiz cihaz kimliği.";
            return false;
        }

        if (req.Enabled == true &&
            !string.IsNullOrEmpty(_excludedCaptureDeviceId) &&
            string.Equals(req.DeviceId, _excludedCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            error = "Geri beslemeyi (eko/döngü) önlemek için kaynak yakalama cihazının kendisine yönlendirme yapılamaz.";
            return false;
        }

        if (!_workers.TryGetValue(req.DeviceId, out var worker))
        {
            error = "Ses çıkış cihazı bulunamadı.";
            return false;
        }

        if (req.Gain.HasValue)
            worker.SetGain(Math.Clamp(req.Gain.Value, 0.0, 2.0));
        if (req.DelayMs.HasValue)
            worker.SetDelayMs(Math.Clamp(req.DelayMs.Value, 0, 500));
        if (req.Enabled.HasValue)
            worker.SetEnabled(req.Enabled.Value);

        return true;
    }

    public void PushAudioFrame(ReadOnlySpan<float> stereo48k)
    {
        if (_disposed) return;

        foreach (var kvp in _workers)
        {
            var worker = kvp.Value;
            if (worker.IsEnabled && !string.Equals(kvp.Key, _excludedCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                worker.WriteSamples(stereo48k);
            }
        }
    }

    public List<RoutedOutputStatus> GetStatuses()
    {
        var list = new List<RoutedOutputStatus>();
        foreach (var kvp in _workers)
        {
            if (!string.IsNullOrEmpty(_excludedCaptureDeviceId) &&
                string.Equals(kvp.Key, _excludedCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                continue; // Do not show active capture source as a route target
            }
            list.Add(kvp.Value.GetStatus());
        }
        list.Sort((a, b) => string.Compare(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var kvp in _workers)
            kvp.Value.Dispose();
        _workers.Clear();
    }

    private sealed class RoutedDeviceWorker : IDisposable
    {
        private const int InputSampleRate = 48000;
        private const int RingCapacityFrames = 96000; // 2.0 seconds of 48kHz stereo

        private readonly string _deviceId;
        private string _deviceName;
        private readonly float[] _ringL = new float[RingCapacityFrames];
        private readonly float[] _ringR = new float[RingCapacityFrames];
        private readonly object _ringLock = new();

        private long _writePos;
        private double _readPos;

        private volatile bool _enabled;
        private double _gain = 1.0;
        private int _delayMs = 0;
        private double _driftPpm;
        private double _bufferFillMs;
        private string _state = "Hazır";

        private CancellationTokenSource? _cts;
        private Thread? _thread;
        private bool _disposed;

        public bool IsEnabled => _enabled;

        public RoutedDeviceWorker(string deviceId, string deviceName)
        {
            _deviceId = deviceId;
            _deviceName = deviceName;
        }

        public void UpdateName(string name) => _deviceName = name;
        public void SetGain(double gain) => Volatile.Write(ref _gain, gain);
        public void SetDelayMs(int delayMs) => Volatile.Write(ref _delayMs, delayMs);

        public void SetEnabled(bool enabled)
        {
            if (_disposed) return;
            if (enabled == _enabled) return;

            _enabled = enabled;
            if (enabled)
            {
                StartWorker();
            }
            else
            {
                StopWorker();
            }
        }

        public void WriteSamples(ReadOnlySpan<float> interleavedStereo)
        {
            int frames = interleavedStereo.Length / 2;
            if (frames <= 0) return;

            lock (_ringLock)
            {
                for (int i = 0; i < frames; i++)
                {
                    int idx = (int)(_writePos % RingCapacityFrames);
                    _ringL[idx] = interleavedStereo[i * 2];
                    _ringR[idx] = interleavedStereo[i * 2 + 1];
                    _writePos++;
                }

                // Prevent unbounded lag if render stalled
                double available = _writePos - _readPos;
                if (available > RingCapacityFrames - 4800)
                {
                    double targetFrames = (Volatile.Read(ref _delayMs) + 35) * (InputSampleRate / 1000.0);
                    _readPos = Math.Max(0, _writePos - targetFrames);
                }
            }
        }

        private void StartWorker()
        {
            StopWorker();
            lock (_ringLock)
            {
                _writePos = 0;
                _readPos = 0;
            }
            _cts = new CancellationTokenSource();
            _state = "Başlatılıyor";
            var token = _cts.Token;
            _thread = new Thread(() => RenderLoop(token))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = $"SyncCast-Route-{_deviceName}"
            };
            _thread.Start();
        }

        private void StopWorker()
        {
            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                cts.Cancel();
                try { _thread?.Join(800); } catch { }
                cts.Dispose();
            }
            _thread = null;
            _driftPpm = 0;
            _bufferFillMs = 0;
            _state = "Hazır";
        }

        private unsafe void RenderLoop(CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows())
            {
                _state = "Yalnızca Windows";
                return;
            }

            int coHr = WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED);
            bool shouldUninit = coHr == 0 || coHr == 1;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    IMMDeviceEnumerator? enumerator = null;
                    IMMDevice? device = null;
                    IAudioClient? audioClient = null;
                    IAudioRenderClient? renderClient = null;
                    IntPtr fmtPtr = IntPtr.Zero;

                    try
                    {
                        enumerator = WasapiInterop.CreateDeviceEnumerator();
                        if (enumerator.GetDevice(_deviceId, out device) < 0 || device == null)
                        {
                            _state = "Cihaz bulunamadı";
                            Thread.Sleep(1000);
                            continue;
                        }

                        var iidAudioClient = WasapiInterop.IID_IAudioClient;
                        if (device.Activate(ref iidAudioClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var clientObj) < 0 ||
                            clientObj is not IAudioClient ac)
                        {
                            _state = "Aktivasyon hatası";
                            Thread.Sleep(1000);
                            continue;
                        }
                        audioClient = ac;

                        if (audioClient.GetMixFormat(out fmtPtr) < 0 || fmtPtr == IntPtr.Zero)
                        {
                            _state = "Format okunamadı";
                            Thread.Sleep(1000);
                            continue;
                        }

                        var fmt = WasapiInterop.ParseWaveFormat(fmtPtr);
                        long bufferDurationHns = 500_000; // 50ms WASAPI render buffer
                        int hr = audioClient.Initialize(
                            AudioClientShareMode.Shared,
                            0,
                            bufferDurationHns,
                            0,
                            fmtPtr,
                            IntPtr.Zero);

                        if (hr < 0)
                        {
                            _state = $"Init hatası (0x{hr:X8})";
                            Thread.Sleep(1000);
                            continue;
                        }

                        audioClient.GetBufferSize(out uint bufferFrameCount);
                        var iidRender = WasapiInterop.IID_IAudioRenderClient;
                        if (audioClient.GetService(ref iidRender, out var renderObj) < 0 ||
                            renderObj is not IAudioRenderClient rc)
                        {
                            _state = "Render servisi alınamadı";
                            Thread.Sleep(1000);
                            continue;
                        }
                        renderClient = rc;

                        if (audioClient.Start() < 0)
                        {
                            _state = "Başlatılamadı";
                            Thread.Sleep(1000);
                            continue;
                        }

                        _state = $"Aktif ({fmt.SampleRate} Hz)";
                        double baseStep = (double)InputSampleRate / fmt.SampleRate;
                        double integralErr = 0;

                        while (!ct.IsCancellationRequested)
                        {
                            hr = audioClient.GetCurrentPadding(out uint padding);
                            if (hr == WasapiInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                                break;
                            if (hr < 0)
                                break;

                            uint framesAvailable = bufferFrameCount - padding;
                            if (framesAvailable < 64)
                            {
                                Thread.Sleep(4);
                                continue;
                            }

                            hr = renderClient.GetBuffer(framesAvailable, out IntPtr dataPtr);
                            if (hr < 0)
                                break;

                            double gain = Volatile.Read(ref _gain);
                            int delayMs = Volatile.Read(ref _delayMs);
                            double targetFrames = (delayMs + 35.0) * (InputSampleRate / 1000.0);

                            double step = baseStep;
                            bool outputSilence = false;

                            lock (_ringLock)
                            {
                                double avail = _writePos - _readPos;
                                _bufferFillMs = avail / (InputSampleRate / 1000.0);

                                if (avail < 480) // <10ms waiting for prefill
                                {
                                    outputSilence = true;
                                    _driftPpm = 0;
                                }
                                else
                                {
                                    double errMs = _bufferFillMs - (delayMs + 35.0);
                                    if (Math.Abs(errMs) > 120.0)
                                    {
                                        // Hard snap when user drags delay slider or recovers from stall
                                        _readPos = Math.Max(0, _writePos - targetFrames);
                                        integralErr = 0;
                                        errMs = 0;
                                    }

                                    // PI controller for smooth clock-drift immunity
                                    integralErr = Math.Clamp(integralErr + errMs * 0.0005, -25.0, 25.0);
                                    double rateAdj = Math.Clamp(1.0 + errMs * 0.000045 + integralErr * 0.00002, 0.996, 1.004);
                                    step = baseStep * rateAdj;
                                    _driftPpm = (rateAdj - 1.0) * 1_000_000.0;

                                    WriteResampledBuffer(dataPtr, (int)framesAvailable, fmt, step, gain);
                                }
                            }

                            uint releaseFlags = outputSilence ? WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT : 0;
                            renderClient.ReleaseBuffer(framesAvailable, releaseFlags);
                            Thread.Sleep(5);
                        }

                        audioClient.Stop();
                    }
                    catch
                    {
                        _state = "Yeniden bağlanıyor...";
                        Thread.Sleep(800);
                    }
                    finally
                    {
                        if (fmtPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fmtPtr);
                        if (renderClient != null) Marshal.ReleaseComObject(renderClient);
                        if (audioClient != null) Marshal.ReleaseComObject(audioClient);
                        if (device != null) Marshal.ReleaseComObject(device);
                        if (enumerator != null) Marshal.ReleaseComObject(enumerator);
                    }
                }
            }
            finally
            {
                if (shouldUninit) WasapiInterop.CoUninitialize();
            }
        }

        private unsafe void WriteResampledBuffer(IntPtr dataPtr, int outFrames, ParsedWaveFormat fmt, double step, double gain)
        {
            int channels = Math.Max(1, fmt.Channels);
            float* floatOut = fmt.IsFloat ? (float*)dataPtr : null;
            short* pcm16Out = (!fmt.IsFloat && fmt.BitsPerSample == 16) ? (short*)dataPtr : null;

            for (int f = 0; f < outFrames; f++)
            {
                float sampleL = 0f;
                float sampleR = 0f;

                if (_readPos + 1 < _writePos)
                {
                    long idx0 = (long)_readPos;
                    double frac = _readPos - idx0;
                    int p0 = (int)(idx0 % RingCapacityFrames);
                    int p1 = (p0 + 1) % RingCapacityFrames;

                    sampleL = (float)((_ringL[p0] * (1.0 - frac) + _ringL[p1] * frac) * gain);
                    sampleR = (float)((_ringR[p0] * (1.0 - frac) + _ringR[p1] * frac) * gain);

                    // Soft clip protection
                    if (MathF.Abs(sampleL) > 0.98f) sampleL = MathF.Tanh(sampleL);
                    if (MathF.Abs(sampleR) > 0.98f) sampleR = MathF.Tanh(sampleR);

                    _readPos += step;
                }

                if (floatOut != null)
                {
                    int baseIdx = f * channels;
                    if (channels == 1)
                    {
                        floatOut[baseIdx] = (sampleL + sampleR) * 0.5f;
                    }
                    else
                    {
                        floatOut[baseIdx] = sampleL;
                        floatOut[baseIdx + 1] = sampleR;
                        for (int c = 2; c < channels; c++)
                            floatOut[baseIdx + c] = 0f;
                    }
                }
                else if (pcm16Out != null)
                {
                    int baseIdx = f * channels;
                    short sL = (short)Math.Clamp(sampleL * 32767f, -32768f, 32767f);
                    short sR = (short)Math.Clamp(sampleR * 32767f, -32768f, 32767f);
                    if (channels == 1)
                    {
                        pcm16Out[baseIdx] = (short)((sL + sR) / 2);
                    }
                    else
                    {
                        pcm16Out[baseIdx] = sL;
                        pcm16Out[baseIdx + 1] = sR;
                        for (int c = 2; c < channels; c++)
                            pcm16Out[baseIdx + c] = 0;
                    }
                }
            }
        }

        public RoutedOutputStatus GetStatus() => new()
        {
            DeviceId = _deviceId,
            DeviceName = _deviceName,
            Enabled = _enabled,
            Gain = Math.Round(Volatile.Read(ref _gain), 2),
            DelayMs = Volatile.Read(ref _delayMs),
            DriftPpm = Math.Round(_driftPpm, 1),
            BufferFillMs = Math.Round(_bufferFillMs, 1),
            State = _state
        };

        public void Dispose()
        {
            _disposed = true;
            _enabled = false;
            StopWorker();
        }
    }
}
