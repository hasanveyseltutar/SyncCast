using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SyncCast.Models;

namespace SyncCast.Streaming;

/// <summary>
/// Discovers active local IPv4 addresses and ranks Wi-Fi / Windows Mobile Hotspot interfaces first
/// so friends in a library can scan the right QR code immediately.
/// </summary>
public static class NetworkDiscovery
{
    public static List<NetworkEndpointInfo> DiscoverEndpoints(int port, string? roomPin = null)
    {
        var list = new List<NetworkEndpointInfo>();
        string pinQuery = string.IsNullOrWhiteSpace(roomPin) ? "" : $"?pin={roomPin}";

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                string nameLower = (ni.Name + " " + ni.Description).ToLowerInvariant();
                bool looksVirtual = nameLower.Contains("vethernet") ||
                                    nameLower.Contains("hyper-v") ||
                                    nameLower.Contains("wsl") ||
                                    nameLower.Contains("vmware") ||
                                    nameLower.Contains("virtualbox") ||
                                    nameLower.Contains("docker") ||
                                    nameLower.Contains("loopback");

                var props = ni.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    string ip = uni.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254."))
                        continue;

                    var (kind, priority) = ClassifyInterface(ni, nameLower, ip, looksVirtual);
                    list.Add(new NetworkEndpointInfo(
                        InterfaceName: ni.Name,
                        IpAddress: ip,
                        ListenerUrl: $"http://{ip}:{port}/listen{pinQuery}",
                        Kind: kind,
                        Priority: priority
                    ));
                }
            }
        }
        catch
        {
            // Fallback below
        }

        // Always provide localhost fallback if no LAN interface is up
        if (list.Count == 0)
        {
            list.Add(new NetworkEndpointInfo(
                InterfaceName: "Localhost",
                IpAddress: "127.0.0.1",
                ListenerUrl: $"http://127.0.0.1:{port}/listen{pinQuery}",
                Kind: "Other",
                Priority: 99
            ));
        }

        list.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        return list;
    }

    private static (string kind, int priority) ClassifyInterface(
        NetworkInterface ni,
        string nameLower,
        string ip,
        bool looksVirtual)
    {
        // Windows Mobile Hotspot creates Microsoft Wi-Fi Direct Virtual Adapter on 192.168.137.1
        if (ip.StartsWith("192.168.137.") || nameLower.Contains("wi-fi direct") || nameLower.Contains("local area connection*"))
            return ("Hotspot", 1);

        if (!looksVirtual && (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || nameLower.Contains("wi-fi") || nameLower.Contains("wireless")))
            return ("Wi-Fi", 2);

        if (!looksVirtual && ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            return ("Ethernet", 3);

        if (looksVirtual)
            return ("Sanal Ağ", 10);

        return ("Yerel Ağ", 5);
    }
}
