using System;
using System.Net.NetworkInformation;

namespace NetMonitor.App.Services;

/// <summary>
/// Current total download/upload speed of the PC, read from the network adapters'
/// byte counters. Needs no admin rights; does not split traffic by app.
/// </summary>
public sealed class LiveSpeedMonitor
{
    private long _lastReceived;
    private long _lastSent;
    private DateTime _lastTime;

    /// <summary>Returns bytes per second since the previous call (0 on the first call).</summary>
    public (double Download, double Upload) Sample()
    {
        var (received, sent) = ReadTotals();
        var now = DateTime.UtcNow;
        double seconds = (now - _lastTime).TotalSeconds;
        bool first = _lastTime == default;

        double down = first || seconds <= 0 ? 0 : Math.Max(0, received - _lastReceived) / seconds;
        double up = first || seconds <= 0 ? 0 : Math.Max(0, sent - _lastSent) / seconds;

        _lastReceived = received;
        _lastSent = sent;
        _lastTime = now;
        return (down, up);
    }

    private static (long Received, long Sent) ReadTotals()
    {
        long received = 0, sent = 0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            try
            {
                var stats = adapter.GetIPStatistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
            catch (NetworkInformationException)
            {
                // Adapter disappeared while reading.
            }
        }
        return (received, sent);
    }
}
