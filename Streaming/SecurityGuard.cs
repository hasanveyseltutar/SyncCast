using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace SyncCast.Streaming;

/// <summary>
/// Dual-layer LAN Security Guard:
/// 1) Strict Loopback (localhost) isolation for Host Dashboard, control APIs, and shutdown endpoints.
/// 2) Cryptographically random 6-digit Room PIN embedded in QR URLs with constant-time validation
///    and per-IP brute-force rate limiting.
/// </summary>
public sealed class SecurityGuard
{
    private const int MaxFailedAttemptsPerWindow = 10;
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    private string _roomPin;
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failedByIp = new();

    public SecurityGuard()
    {
        _roomPin = GeneratePin();
    }

    public string RoomPin => Volatile.Read(ref _roomPin);

    public string RotatePin()
    {
        string next = GeneratePin();
        Volatile.Write(ref _roomPin, next);
        return next;
    }

    public static bool IsLocalhost(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4())) return true;
        return false;
    }

    public static string GetClientIpKey(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return "unknown";
        return ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
    }

    public bool IsRateLimited(string ipKey)
    {
        if (!_failedByIp.TryGetValue(ipKey, out var list)) return false;
        var cutoff = DateTimeOffset.UtcNow - RateLimitWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxFailedAttemptsPerWindow;
        }
    }

    public bool ValidatePin(string? providedPin, string ipKey, out bool rateLimited)
    {
        rateLimited = IsRateLimited(ipKey);
        if (rateLimited) return false;

        string expected = RoomPin;
        string candidate = (providedPin ?? "").Trim();

        byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate);

        bool match = expectedBytes.Length == candidateBytes.Length &&
                     CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);

        if (!match)
        {
            var list = _failedByIp.GetOrAdd(ipKey, _ => new List<DateTimeOffset>());
            var cutoff = DateTimeOffset.UtcNow - RateLimitWindow;
            lock (list)
            {
                list.RemoveAll(t => t < cutoff);
                list.Add(DateTimeOffset.UtcNow);
                rateLimited = list.Count >= MaxFailedAttemptsPerWindow;
            }
        }

        return match;
    }

    private static string GeneratePin()
    {
        return RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    }
}
