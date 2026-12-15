using System.Text.Json;
using SyncCast.Audio;
using SyncCast.Dsp;
using SyncCast.Models;
using SyncCast.Streaming;

int port = 5858;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedPort))
        port = parsedPort;
}
if (int.TryParse(Environment.GetEnvironmentVariable("SYNCCAST_PORT"), out int envPort))
    port = envPort;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var audioEngine = new AudioEngine();
var multiRouter = new MultiDeviceRouter();
var broadcastHub = new BroadcastHub();
var securityGuard = new SecurityGuard();

var cachedDevices = WasapiDeviceCatalog.EnumerateRenderDevices();
multiRouter.SyncDeviceList(cachedDevices);
var cachedNetworks = NetworkDiscovery.DiscoverEndpoints(port, securityGuard.RoomPin);
long lastDiscoveryRefreshMs = Environment.TickCount64;
object discoveryLock = new();

audioEngine.ActiveCaptureDeviceChanged += activeId =>
{
    multiRouter.SetExcludedCaptureDevice(activeId);
};

audioEngine.FrameReady += (stereo48k, isSyncPulse, timestampUs) =>
{
    broadcastHub.OnAudioFrame(stereo48k, isSyncPulse, timestampUs);
    multiRouter.PushAudioFrame(stereo48k);
};

void RefreshDiscovery(bool force = false)
{
    long now = Environment.TickCount64;
    if (!force && now - Volatile.Read(ref lastDiscoveryRefreshMs) < 5000)
        return;

    lock (discoveryLock)
    {
        if (!force && now - lastDiscoveryRefreshMs < 5000)
            return;
        cachedDevices = WasapiDeviceCatalog.EnumerateRenderDevices();
        multiRouter.SyncDeviceList(cachedDevices);
        cachedNetworks = NetworkDiscovery.DiscoverEndpoints(port, securityGuard.RoomPin);
        lastDiscoveryRefreshMs = now;
    }
}

HostStatusSnapshot BuildSnapshot()
{
    RefreshDiscovery(force: false);
    var (peakL, peakR, rmsL, rmsR, wave) = audioEngine.GetMeterSnapshot();

    List<AudioDeviceInfo> devices;
    List<NetworkEndpointInfo> networks;
    lock (discoveryLock)
    {
        devices = new List<AudioDeviceInfo>(cachedDevices);
        networks = new List<NetworkEndpointInfo>(cachedNetworks);
    }

    return new HostStatusSnapshot
    {
        IsStreaming = audioEngine.IsStreaming,
        SourceMode = audioEngine.SourceMode.ToString(),
        SelectedCaptureDeviceId = audioEngine.SelectedDeviceId,
        ActiveCaptureDeviceName = audioEngine.ActiveCaptureDeviceName,
        CaptureNativeRate = audioEngine.CaptureNativeRate,
        CaptureNativeChannels = audioEngine.CaptureNativeChannels,
        CaptureStatus = audioEngine.CaptureStatus,
        Codec = broadcastHub.Codec.ToString(),
        MasterGain = Math.Round(audioEngine.MasterGain, 2),
        SyncPulseOverlay = audioEngine.SyncPulseOverlay,
        ServerClockUs = AudioEngine.GetServerClockUs(),
        Port = port,
        RoomPin = securityGuard.RoomPin,
        LocalhostAdminOnly = true,
        PeakLeft = Math.Round(peakL, 4),
        PeakRight = Math.Round(peakR, 4),
        RmsLeft = Math.Round(rmsL, 4),
        RmsRight = Math.Round(rmsR, 4),
        OutgoingBitrateKbps = broadcastHub.OutgoingBitrateKbps,
        RawBitrateKbps = broadcastHub.RawBitrateKbps,
        CompressionRatio = broadcastHub.CompressionRatio,
        PacketsPerSecond = broadcastHub.PacketsPerSecond,
        TotalFramesBroadcast = broadcastHub.TotalFramesBroadcast,
        WaveformPreview = wave,
        Listeners = broadcastHub.GetListenersSnapshot(),
        AudioDevices = devices,
        RoutedOutputs = multiRouter.GetStatuses(),
        NetworkEndpoints = networks
    };
}

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(15)
});

// Layer 1 Security: Lock Host Dashboard, Admin APIs, and Host WebSocket strictly to localhost
app.Use(async (ctx, next) =>
{
    string path = ctx.Request.Path.Value ?? "/";
    bool isLocal = SecurityGuard.IsLocalhost(ctx);

    if (!isLocal)
    {
        // Redirect remote visitors on "/" smoothly to the PIN-protected listener view
        if (path == "/")
        {
            ctx.Response.Redirect("/listen");
            return;
        }

        bool isAdminPath =
            path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/js/host.js", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/js/qr.js", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/ws/host", StringComparison.OrdinalIgnoreCase) ||
            (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
             !path.Equals("/api/auth/verify", StringComparison.OrdinalIgnoreCase));

        if (isAdminPath)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new
            {
                error = "Yönetim paneli ve API yalnızca ana bilgisayardan (localhost) erişilebilir."
            });
            return;
        }
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

// Clean mobile listener URL: http://<ip>:5858/listen
app.MapGet("/listen", async ctx =>
{
    ctx.Response.ContentType = "text/html; charset=utf-8";
    string path = Path.Combine(app.Environment.WebRootPath, "listen.html");
    await ctx.Response.SendFileAsync(path);
});

// REST API
app.MapGet("/api/status", () => Results.Ok(BuildSnapshot()));

app.MapPost("/api/devices/refresh", () =>
{
    RefreshDiscovery(force: true);
    return Results.Ok(BuildSnapshot());
});

app.MapPost("/api/config", (HostConfigUpdateRequest req) =>
{
    AudioSourceMode? parsedMode = null;
    if (!string.IsNullOrWhiteSpace(req.SourceMode) &&
        Enum.TryParse<AudioSourceMode>(req.SourceMode, true, out var m))
    {
        parsedMode = m;
    }

    if (!string.IsNullOrWhiteSpace(req.Codec) &&
        Enum.TryParse<AudioCodecMode>(req.Codec, true, out var c))
    {
        broadcastHub.Codec = c;
    }

    bool updateDevice = req.CaptureDeviceId != null;
    audioEngine.Configure(
        sourceMode: parsedMode,
        captureDeviceId: req.CaptureDeviceId == "__default__" ? null : req.CaptureDeviceId,
        updateCaptureDevice: updateDevice,
        masterGain: req.MasterGain,
        syncPulseOverlay: req.SyncPulseOverlay,
        isStreaming: req.IsStreaming
    );

    return Results.Ok(BuildSnapshot());
});

app.MapPost("/api/routes", (RouteOutputUpdateRequest req) =>
{
    if (!multiRouter.UpdateOutput(req, out string? error))
        return Results.BadRequest(new { error });

    return Results.Ok(new { routedOutputs = multiRouter.GetStatuses() });
});

app.MapDelete("/api/listeners/{id}", (string id) =>
{
    bool ok = broadcastHub.KickListener(id);
    return ok ? Results.Ok(new { kicked = id }) : Results.NotFound();
});

app.MapPost("/api/shutdown", () =>
{
    _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(180);
            await broadcastHub.NotifyAllShutdownAsync();
            audioEngine.Dispose();
            multiRouter.Dispose();
            broadcastHub.Dispose();
        }
        catch { }
        finally
        {
            app.Lifetime.StopApplication();
        }
    });

    return Results.Ok(new
    {
        status = "shutting_down",
        message = "SyncCast tamamen kapatılıyor. Tüm ses kancaları ve bağlantılar serbest bırakıldı."
    });
});

app.MapGet("/api/selftest", () =>
{
    var (snrDb, ratio) = ImaAdpcmCodec.RunSelfTest();
    return Results.Ok(new
    {
        status = "ok",
        adpcmSnrDb = snrDb,
        adpcmCompressionRatio = ratio,
        sampleRate = AudioEngine.TargetSampleRate,
        frameSamples = AudioEngine.FrameSamples,
        serverClockUs = AudioEngine.GetServerClockUs(),
        audioDevicesDetected = cachedDevices.Count,
        networkEndpointsDetected = cachedNetworks.Count
    });
});

// Public PIN verification endpoint for mobile listener UI (rate-limited)
app.MapGet("/api/auth/verify", (HttpContext ctx) =>
{
    string? pin = ctx.Request.Query["pin"].FirstOrDefault();
    string ipKey = SecurityGuard.GetClientIpKey(ctx);
    bool valid = securityGuard.ValidatePin(pin, ipKey, out bool rateLimited);
    if (rateLimited)
        return Results.Json(new { valid = false, error = "Çok fazla hatalı deneme. 1 dakika sonra tekrar deneyin." }, statusCode: StatusCodes.Status429TooManyRequests);
    if (!valid)
        return Results.Json(new { valid = false, error = "Oda PIN kodu hatalı veya eksik." }, statusCode: StatusCodes.Status401Unauthorized);
    return Results.Ok(new { valid = true });
});

// Localhost-only: Rotate 6-digit Room PIN immediately
app.MapPost("/api/pin/rotate", () =>
{
    securityGuard.RotatePin();
    RefreshDiscovery(force: true);
    return Results.Ok(BuildSnapshot());
});

// Continuous HTTP WAV fallback stream for mobile background listening (PIN-protected)
app.MapGet("/stream/live.wav", async (HttpContext ctx) =>
{
    string? pin = ctx.Request.Query["pin"].FirstOrDefault();
    string ipKey = SecurityGuard.GetClientIpKey(ctx);
    if (!securityGuard.ValidatePin(pin, ipKey, out bool rateLimited))
    {
        ctx.Response.StatusCode = rateLimited ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = rateLimited ? "Çok fazla hatalı PIN denemesi." : "Geçerli Oda PIN kodu gerekli." });
        return;
    }
    await broadcastHub.HandleHttpWavStreamAsync(ctx, ctx.RequestAborted);
});

// WebSocket: Mobile / Browser Listener Audio & Clock Sync Channel (PIN-protected)
app.Map("/ws/listen", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    string? pin = ctx.Request.Query["pin"].FirstOrDefault();
    string ipKey = SecurityGuard.GetClientIpKey(ctx);
    if (!securityGuard.ValidatePin(pin, ipKey, out bool rateLimited))
    {
        ctx.Response.StatusCode = rateLimited ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = rateLimited ? "Çok fazla hatalı PIN denemesi." : "Geçerli Oda PIN kodu gerekli." });
        return;
    }

    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    string remoteIp = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "unknown";
    string? ua = ctx.Request.Headers.UserAgent.FirstOrDefault();
    await broadcastHub.HandleListenerWebSocketAsync(ws, remoteIp, ua, app.Lifetime.ApplicationStopping);
});

// WebSocket: Host Dashboard Live 20Hz Telemetry & Oscilloscope Channel
app.Map("/ws/host", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await broadcastHub.HandleHostDashboardWebSocketAsync(ws, BuildSnapshot, app.Lifetime.ApplicationStopping);
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    audioEngine.Dispose();
    multiRouter.Dispose();
    broadcastHub.Dispose();
});

audioEngine.Start();

Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine("============================================================");
Console.WriteLine("  SyncCast v1.0 - Coklu Cihaz Senkron Ses Yayin Sistemi");
Console.WriteLine("============================================================");
Console.ResetColor();
Console.WriteLine($"  Host Kontrol Paneli : http://localhost:{port}  (Yalnizca localhost)");
Console.WriteLine($"  Oda Guvenlik PIN'i  : {securityGuard.RoomPin}  (QR koduna otomatik gomulu)");
foreach (var ep in cachedNetworks)
{
    Console.WriteLine($"  Dinleyici ({ep.Kind,-8}): {ep.ListenerUrl}");
}
Console.WriteLine("  Kapatmak icin Ctrl+C tusuna basin.");
Console.WriteLine();

app.Run();
