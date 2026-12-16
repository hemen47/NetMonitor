using System;
using System.Linq;
using System.Net.NetworkInformation;
using NetMonitor.Core;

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

    // Which adapters count is slow to work out (gateway lookup), so it is cached and
    // refreshed when the network changes, or every 30 seconds at most.
    private static readonly TimeSpan AdapterListMaxAge = TimeSpan.FromSeconds(30);
    private NetworkInterface[] _adapters = [];
    private DateTime _adaptersRead;
    private volatile bool _networkChanged = true;

    public LiveSpeedMonitor()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => _networkChanged = true;
        NetworkChange.NetworkAvailabilityChanged += (_, _) => _networkChanged = true;
    }

    private (long Received, long Sent) ReadTotals()
    {
        if (_networkChanged || DateTime.UtcNow - _adaptersRead > AdapterListMaxAge)
        {
            _networkChanged = false;
            _adaptersRead = DateTime.UtcNow;
            // Real adapters only: traffic on TUN/VPN adapters is counted again when the relay sends it out.
            _adapters = NetworkInterface.GetAllNetworkInterfaces().Where(NetworkAdapters.IsInternetAdapter).ToArray();
        }

        long received = 0, sent = 0;
        foreach (var adapter in _adapters)
        {
            try
            {
                var stats = adapter.GetIPStatistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
            catch (NetworkInformationException)
            {
                // Adapter disappeared while reading.
                _networkChanged = true;
            }
        }
        return (received, sent);
    }
}
