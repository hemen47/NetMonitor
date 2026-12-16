using System.Net;
using System.Net.NetworkInformation;

namespace NetMonitor.Core;

/// <summary>Sorts network adapters into "real" ones and virtual tunnels (TUN/VPN adapters).</summary>
public static class NetworkAdapters
{
    /// <summary>IANA type 53, "propVirtual": what Wintun, sing-tun, Tailscale and OpenVPN DCO report.</summary>
    private const NetworkInterfaceType PropVirtual = (NetworkInterfaceType)53;

    /// <summary>
    /// True for adapters whose traffic is relayed by a program on this PC (TUN adapters).
    /// Bytes on them are already counted on the real adapter when the relay sends them out.
    /// </summary>
    public static bool IsTunnel(NetworkInterface adapter) =>
        adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or PropVirtual ||
        adapter.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
        adapter.Description.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for adapters that carry traffic to the outside: up, not loopback, not a tunnel,
    /// and with a default gateway (this leaves out WSL, Hyper-V and VirtualBox host-only adapters).
    /// </summary>
    public static bool IsInternetAdapter(NetworkInterface adapter)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up ||
            adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
            IsTunnel(adapter))
            return false;
        try
        {
            return adapter.GetIPProperties().GatewayAddresses.Any(g =>
                !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    /// <summary>Local IP addresses of every tunnel adapter that is up.</summary>
    public static HashSet<IPAddress> GetTunnelAddresses()
    {
        var result = new HashSet<IPAddress>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !IsTunnel(adapter))
                continue;
            try
            {
                foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                    result.Add(address.Address);
            }
            catch (NetworkInformationException)
            {
                // Adapter disappeared while reading.
            }
        }
        return result;
    }
}
