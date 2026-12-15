using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using SyncCast.Audio;
using SyncCast.Dsp;
using SyncCast.Models;

namespace SyncCast.Streaming;

/// <summary>
/// Multi-client real-time WebSocket audio broadcaster, NTP-style clock sync responder,
/// HTTP continuous WAV fallback streamer, and Host Dashboard telemetry hub.
/// </summary>
public sealed class BroadcastHub : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly AudioPacketBuilder _packetBuilder = new();
    private readonly ConcurrentDictionary<string, ListenerSession> _listeners = new();
    private readonly ConcurrentDictionary<string, Channel<byte[]>> _httpWavClients = new();
    private readonly ConcurrentDictionary<string, WebSocket> _hostSockets = new();

    private volatile AudioCodecMode _codec = AudioCodecMode.ImaAdpcm;
    private long _totalFramesBroadcast;
    private long _bytesSentWindow;
    private long _rawBytesWindow;
    private int _packetsWindow;
    private long _lastStatsTimestampUs = AudioEngine.GetServerClockUs();

    private double _outgoingBitrateKbps;
    private double _rawBitrateKbps = 1536.0;
    private double _compressionRatio = 3.97;
    private double _packetsPerSecond;
    private int _listenerCounter;

    public AudioCodecMode Codec
    {
        get => _codec;
        set => _codec = value;
    }

    public double OutgoingBitrateKbps => _outgoingBitrateKbps;
    public double RawBitrateKbps => _rawBitrateKbps;
    public double CompressionRatio => _compressionRatio;
    public double PacketsPerSecond => _packetsPerSecond;
    public long TotalFramesBroadcast => Interlocked.Read(ref _totalFramesBroadcast);

    public void OnAudioFrame(ReadOnlySpan<float> stereo48k, bool isSyncPulse, long serverTimestampUs)
    {
        var codec = _codec;
        byte[] packet = _packetBuilder.BuildPacket(stereo48k, codec, serverTimestampUs, isSyncPulse, out int rawBytes);
        Interlocked.Increment(ref _totalFramesBroadcast);

        // Fan-out binary WebSocket packet to all connected mobile/web listeners
        foreach (var kvp in _listeners)
        {
            kvp.Value.EnqueueAudioPacket(packet);
        }

        // Fan-out raw PCM16 to any background HTTP WAV clients
        if (!_httpWavClients.IsEmpty)
        {
            byte[] pcm = AudioPacketBuilder.EncodePcm16Payload(stereo48k);
            foreach (var kvp in _httpWavClients)
            {
                kvp.Value.Writer.TryWrite(pcm);
            }
        }

        // Update rolling 1-second bitrate & packet rate telemetry
        _bytesSentWindow += packet.Length;
        _rawBytesWindow += rawBytes;
        _packetsWindow++;

        long elapsedUs = serverTimestampUs - _lastStatsTimestampUs;
        if (elapsedUs >= 1_000_000)
        {
            double secs = elapsedUs / 1_000_000.0;
            _outgoingBitrateKbps = Math.Round((_bytesSentWindow * 8.0 / 1000.0) / secs, 1);
            _rawBitrateKbps = Math.Round((_rawBytesWindow * 8.0 / 1000.0) / secs, 1);
            _compressionRatio = _bytesSentWindow > 0 ? Math.Round((double)_rawBytesWindow / _bytesSentWindow, 2) : 1.0;
            _packetsPerSecond = Math.Round(_packetsWindow / secs, 1);

            _bytesSentWindow = 0;
            _rawBytesWindow = 0;
            _packetsWindow = 0;
            _lastStatsTimestampUs = serverTimestampUs;
        }
    }

    public List<ListenerTelemetry> GetListenersSnapshot()
    {
        var list = new List<ListenerTelemetry>(_listeners.Count);
        foreach (var kvp in _listeners)
        {
            list.Add(kvp.Value.SnapshotTelemetry());
        }
        list.Sort((a, b) => a.ConnectedAtUnixMs.CompareTo(b.ConnectedAtUnixMs));
        return list;
    }

    public bool KickListener(string listenerId)
    {
        if (_listeners.TryRemove(listenerId, out var session))
        {
            session.RequestClose();
            return true;
        }
        return false;
    }

    public async Task NotifyAllShutdownAsync()
    {
        var tasks = new List<Task>();
        foreach (var kvp in _listeners)
        {
            var session = kvp.Value;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(300);
                    await session.SendJsonAsync(new
                    {
                        type = "host_shutdown",
                        message = "Yayın ev sahibi tarafından tamamen kapatıldı."
                    }, cts.Token);
                }
                catch { }
                finally
                {
                    session.RequestClose();
                }
            }));
        }

        foreach (var kvp in _httpWavClients)
        {
            kvp.Value.Writer.TryComplete();
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }
    }

    public async Task HandleListenerWebSocketAsync(WebSocket ws, string remoteIp, string? userAgent, CancellationToken appCt)
    {
        int num = Interlocked.Increment(ref _listenerCounter);
        string id = Guid.NewGuid().ToString("N")[..10];
        string deviceLabel = ParseDeviceLabel(userAgent);

        var session = new ListenerSession(id, $"Dinleyici #{num}", deviceLabel, remoteIp, ws);
        _listeners[id] = session;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(appCt, session.CloseToken);
        var ct = linkedCts.Token;

        try
        {
            // Send immediate welcome + server clock anchor
            await session.SendJsonAsync(new
            {
                type = "welcome",
                id,
                name = session.Telemetry.Name,
                sampleRate = AudioEngine.TargetSampleRate,
                frameSamples = AudioEngine.FrameSamples,
                codec = _codec.ToString(),
                serverUs = AudioEngine.GetServerClockUs()
            }, ct);

            var sendTask = session.RunSendLoopAsync(ct);
            var recvTask = RunListenerReceiveLoopAsync(session, ct);

            await Task.WhenAny(sendTask, recvTask);
            session.RequestClose();
            await Task.WhenAll(
                sendTask.ContinueWith(_ => { }),
                recvTask.ContinueWith(_ => { }));
        }
        catch
        {
            // Normal disconnect
        }
        finally
        {
            _listeners.TryRemove(id, out _);
            await SafeCloseSocketAsync(ws);
            session.Dispose();
        }
    }

    private async Task RunListenerReceiveLoopAsync(ListenerSession session, CancellationToken ct)
    {
        byte[] recvBuf = new byte[4096];
        var ws = session.Socket;

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await ws.ReceiveAsync(recvBuf, ct);
            }
            catch
            {
                break;
            }

            if (result.MessageType == WebSocketMessageType.Close)
                break;

            if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage)
                continue;

            try
            {
                using var doc = JsonDocument.Parse(recvBuf.AsMemory(0, result.Count));
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var typeEl)) continue;
                string? msgType = typeEl.GetString();

                if (msgType == "sync_ping")
                {
                    // Respond with minimum possible latency for NTP-style Cristian's algorithm clock sync
                    long serverUs = AudioEngine.GetServerClockUs();
                    double t0 = root.TryGetProperty("t0", out var t0El) ? t0El.GetDouble() : 0;
                    await session.SendJsonAsync(new
                    {
                        type = "sync_pong",
                        t0,
                        serverUs
                    }, ct);
                }
                else if (msgType == "hello")
                {
                    if (root.TryGetProperty("name", out var nameEl))
                    {
                        string? rawName = nameEl.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawName))
                            session.UpdateName(rawName.Length > 28 ? rawName[..28] : rawName);
                    }
                }
                else if (msgType == "telemetry")
                {
                    session.UpdateTelemetry(root);
                }
            }
            catch
            {
                // Ignore malformed client messages
            }
        }
    }

    /// <summary>
    /// Continuous HTTP WAV stream fallback (48kHz 16-bit Stereo, indefinite RIFF header)
    /// for mobile lock-screen/background audio playback when Web Audio API is paused by OS.
    /// </summary>
    public async Task HandleHttpWavStreamAsync(HttpContext ctx, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(12)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _httpWavClients[id] = channel;

        try
        {
            ctx.Response.ContentType = "audio/wav";
            ctx.Response.Headers.CacheControl = "no-store, no-cache";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

            byte[] wavHeader = BuildStreamingWavHeader(AudioEngine.TargetSampleRate, 2, 16);
            await ctx.Response.Body.WriteAsync(wavHeader, ct);
            await ctx.Response.Body.FlushAsync(ct);

            await foreach (var pcmChunk in channel.Reader.ReadAllAsync(ct))
            {
                await ctx.Response.Body.WriteAsync(pcmChunk, ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch
        {
            // Client closed stream
        }
        finally
        {
            _httpWavClients.TryRemove(id, out _);
        }
    }

    public async Task HandleHostDashboardWebSocketAsync(WebSocket ws, Func<HostStatusSnapshot> snapshotProvider, CancellationToken appCt)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        _hostSockets[id] = ws;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        var ct = cts.Token;

        var recvTask = Task.Run(async () =>
        {
            byte[] buf = new byte[512];
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                try
                {
                    var res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                }
                catch { break; }
            }
            cts.Cancel();
        }, ct);

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var snap = snapshotProvider();
                byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(snap, JsonOpts);
                await ws.SendAsync(jsonBytes, WebSocketMessageType.Text, true, ct);
                await Task.Delay(50, ct); // 20 Hz live oscilloscope & telemetry stream
            }
        }
        catch
        {
            // Host tab closed
        }
        finally
        {
            _hostSockets.TryRemove(id, out _);
            cts.Cancel();
            await SafeCloseSocketAsync(ws);
            await recvTask.ContinueWith(_ => { });
        }
    }

    private static byte[] BuildStreamingWavHeader(int sampleRate, short channels, short bitsPerSample)
    {
        byte[] hdr = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(hdr, 0);
        BitConverter.GetBytes(0x7FFFFFFFu).CopyTo(hdr, 4); // Indefinite stream length
        Encoding.ASCII.GetBytes("WAVE").CopyTo(hdr, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(hdr, 12);
        BitConverter.GetBytes(16).CopyTo(hdr, 16);
        BitConverter.GetBytes((short)1).CopyTo(hdr, 20); // PCM
        BitConverter.GetBytes(channels).CopyTo(hdr, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(hdr, 24);
        BitConverter.GetBytes(sampleRate * channels * (bitsPerSample / 8)).CopyTo(hdr, 28);
        BitConverter.GetBytes((short)(channels * (bitsPerSample / 8))).CopyTo(hdr, 32);
        BitConverter.GetBytes(bitsPerSample).CopyTo(hdr, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(hdr, 36);
        BitConverter.GetBytes(0x7FFFFF00u).CopyTo(hdr, 40);
        return hdr;
    }

    private static string ParseDeviceLabel(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Web İstemci";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android Telefon";
        if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "Windows PC";
        if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)) return "Mac";
        if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase)) return "Linux";
        return "Web İstemci";
    }

    private static async Task SafeCloseSocketAsync(WebSocket ws)
    {
        try
        {
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(500);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", closeCts.Token);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        foreach (var kvp in _listeners)
        {
            kvp.Value.RequestClose();
            kvp.Value.Dispose();
        }
        _listeners.Clear();
    }

    private sealed class ListenerSession : IDisposable
    {
        private readonly Channel<byte[]> _audioChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly CancellationTokenSource _closeCts = new();
        private readonly object _telemetryLock = new();

        public WebSocket Socket { get; }
        public ListenerTelemetry Telemetry { get; }
        public CancellationToken CloseToken => _closeCts.Token;

        public ListenerSession(string id, string name, string deviceLabel, string remoteIp, WebSocket socket)
        {
            Socket = socket;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Telemetry = new ListenerTelemetry
            {
                Id = id,
                Name = name,
                DeviceLabel = deviceLabel,
                RemoteIp = remoteIp,
                ConnectedAtUnixMs = now,
                LastSeenUnixMs = now
            };
        }

        public void EnqueueAudioPacket(byte[] packet)
        {
            _audioChannel.Writer.TryWrite(packet);
        }

        public void UpdateName(string name)
        {
            lock (_telemetryLock) { Telemetry.Name = name; }
        }

        public void UpdateTelemetry(JsonElement root)
        {
            lock (_telemetryLock)
            {
                if (root.TryGetProperty("rttMs", out var v) && v.TryGetDouble(out var d)) Telemetry.RttMs = Math.Round(d, 1);
                if (root.TryGetProperty("jitterMs", out v) && v.TryGetDouble(out d)) Telemetry.JitterMs = Math.Round(d, 1);
                if (root.TryGetProperty("bufferMs", out v) && v.TryGetDouble(out d)) Telemetry.BufferMs = Math.Round(d, 1);
                if (root.TryGetProperty("targetBufferMs", out v) && v.TryGetDouble(out d)) Telemetry.TargetBufferMs = Math.Round(d, 1);
                if (root.TryGetProperty("driftPpm", out v) && v.TryGetDouble(out d)) Telemetry.DriftPpm = Math.Round(d, 0);
                if (root.TryGetProperty("lipSyncMs", out v) && v.TryGetDouble(out d)) Telemetry.LipSyncMs = Math.Round(d, 0);
                if (root.TryGetProperty("dropped", out v) && v.TryGetInt64(out var l)) Telemetry.PacketsDropped = l;
                Telemetry.LastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }

        public ListenerTelemetry SnapshotTelemetry()
        {
            lock (_telemetryLock)
            {
                return new ListenerTelemetry
                {
                    Id = Telemetry.Id,
                    Name = Telemetry.Name,
                    DeviceLabel = Telemetry.DeviceLabel,
                    RemoteIp = Telemetry.RemoteIp,
                    ConnectedAtUnixMs = Telemetry.ConnectedAtUnixMs,
                    RttMs = Telemetry.RttMs,
                    JitterMs = Telemetry.JitterMs,
                    BufferMs = Telemetry.BufferMs,
                    TargetBufferMs = Telemetry.TargetBufferMs,
                    DriftPpm = Telemetry.DriftPpm,
                    LipSyncMs = Telemetry.LipSyncMs,
                    PacketsDropped = Telemetry.PacketsDropped,
                    PacketsSent = Telemetry.PacketsSent,
                    LastSeenUnixMs = Telemetry.LastSeenUnixMs
                };
            }
        }

        public async Task SendJsonAsync(object payload, CancellationToken ct)
        {
            if (Socket.State != WebSocketState.Open) return;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
            await _sendLock.WaitAsync(ct);
            try
            {
                if (Socket.State == WebSocketState.Open)
                    await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            await foreach (var packet in _audioChannel.Reader.ReadAllAsync(ct))
            {
                if (Socket.State != WebSocketState.Open) break;
                await _sendLock.WaitAsync(ct);
                try
                {
                    if (Socket.State == WebSocketState.Open)
                    {
                        await Socket.SendAsync(packet, WebSocketMessageType.Binary, true, ct);
                        lock (_telemetryLock) { Telemetry.PacketsSent++; }
                    }
                }
                finally
                {
                    _sendLock.Release();
                }
            }
        }

        public void RequestClose()
        {
            try { _closeCts.Cancel(); } catch { }
            _audioChannel.Writer.TryComplete();
        }

        public void Dispose()
        {
            _closeCts.Dispose();
            _sendLock.Dispose();
        }
    }
}
