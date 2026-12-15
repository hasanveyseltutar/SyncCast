using System.Text.Json.Serialization;

namespace SyncCast.Models;

public enum AudioCodecMode : byte
{
    ImaAdpcm = 1,
    Pcm16 = 2
}

public enum AudioSourceMode
{
    WasapiLoopback,
    DemoSynth,
    SyncCalibration
}

public sealed record AudioDeviceInfo(
    string Id,
    string Name,
    bool IsDefault,
    int SampleRate,
    int Channels
);

public sealed record NetworkEndpointInfo(
    string InterfaceName,
    string IpAddress,
    string ListenerUrl,
    string Kind, // "Hotspot", "Wi-Fi", "Ethernet", "Other"
    int Priority
);

public sealed class ListenerTelemetry
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "Dinleyici";
    public string DeviceLabel { get; set; } = "Mobil Tarayıcı";
    public string RemoteIp { get; set; } = "";
    public long ConnectedAtUnixMs { get; init; }
    public double RttMs { get; set; }
    public double JitterMs { get; set; }
    public double BufferMs { get; set; }
    public double TargetBufferMs { get; set; } = 70;
    public double DriftPpm { get; set; }
    public double LipSyncMs { get; set; }
    public long PacketsDropped { get; set; }
    public long PacketsSent { get; set; }
    public double LastSeenUnixMs { get; set; }
}

public sealed class RoutedOutputStatus
{
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; set; } = "";
    public bool Enabled { get; set; }
    public double Gain { get; set; } = 1.0;
    public int DelayMs { get; set; } = 0;
    public double DriftPpm { get; set; }
    public double BufferFillMs { get; set; }
    public string State { get; set; } = "Hazır";
}

public sealed class HostStatusSnapshot
{
    public bool IsStreaming { get; set; }
    public string SourceMode { get; set; } = nameof(AudioSourceMode.WasapiLoopback);
    public string? SelectedCaptureDeviceId { get; set; }
    public string ActiveCaptureDeviceName { get; set; } = "";
    public int CaptureNativeRate { get; set; } = 48000;
    public int CaptureNativeChannels { get; set; } = 2;
    public string CaptureStatus { get; set; } = "Bekliyor";
    public string Codec { get; set; } = nameof(AudioCodecMode.ImaAdpcm);
    public double MasterGain { get; set; } = 1.0;
    public bool SyncPulseOverlay { get; set; }
    public long ServerClockUs { get; set; }
    public int Port { get; set; } = 5858;
    public string RoomPin { get; set; } = "";
    public bool LocalhostAdminOnly { get; set; } = true;
    public double PeakLeft { get; set; }
    public double PeakRight { get; set; }
    public double RmsLeft { get; set; }
    public double RmsRight { get; set; }
    public double OutgoingBitrateKbps { get; set; }
    public double RawBitrateKbps { get; set; }
    public double CompressionRatio { get; set; }
    public double PacketsPerSecond { get; set; }
    public long TotalFramesBroadcast { get; set; }
    public float[] WaveformPreview { get; set; } = Array.Empty<float>();
    public List<ListenerTelemetry> Listeners { get; set; } = new();
    public List<AudioDeviceInfo> AudioDevices { get; set; } = new();
    public List<RoutedOutputStatus> RoutedOutputs { get; set; } = new();
    public List<NetworkEndpointInfo> NetworkEndpoints { get; set; } = new();
}

public sealed class HostConfigUpdateRequest
{
    public string? SourceMode { get; set; }
    public string? CaptureDeviceId { get; set; }
    public string? Codec { get; set; }
    public double? MasterGain { get; set; }
    public bool? SyncPulseOverlay { get; set; }
    public bool? IsStreaming { get; set; }
}

public sealed class RouteOutputUpdateRequest
{
    public string DeviceId { get; set; } = "";
    public bool? Enabled { get; set; }
    public double? Gain { get; set; }
    public int? DelayMs { get; set; }
}
