using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using NetMonitor.Core;

namespace NetMonitor.Collector;

/// <summary>
/// Listens to Windows kernel network events (ETW) and stores bytes per app per minute.
///
/// Flow:
///   1. Start an ETW session with the kernel "NetworkTCPIP" and "Process" keywords.
///   2. Each TCP/UDP send or receive event gives a PID and a byte count.
///   3. Bytes are summed in memory per (minute, app).
///   4. Every 15 seconds the sums are written to SQLite.
///   5. Every half second the per-app speed and running totals are written to live.txt (see <see cref="LiveRates"/>).
///
/// Proxy relays (xray, sing-box, ... see <see cref="ProxyRelays"/>): an app's traffic that goes through a
/// TUN adapter or a local proxy port is counted for the app, and the same amount is taken off the relays,
/// which would otherwise count it a second time when they send it on to the server.
/// </summary>
internal sealed class NetworkCollector : IDisposable
{
    private const string SessionName = "NetMonitorKernelSession";
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CompactInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan KeepMinuteDetailFor = TimeSpan.FromDays(30);

    private readonly UsageDatabase _db = UsageDatabase.OpenForWriting();
    private readonly ProcessResolver _resolver = new();
    private readonly RelayPorts _relayPorts;
    private volatile HashSet<IPAddress> _tunnelAddresses = new();
    private readonly Dictionary<string, long> _appIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pendingGate = new();
    private readonly object _dbGate = new();

    private Dictionary<(long Minute, AppIdentity App), Counter> _pending = new();
    private Dictionary<string, Counter> _live = new(StringComparer.OrdinalIgnoreCase);
    // Bytes apps moved through a relay (TUN adapter or local proxy port), per minute and for the live view.
    private Dictionary<long, Counter> _pendingTunneled = new();
    private Counter _liveTunneled = new();
    // Bytes per app since the collector started. The app subtracts two readings to measure a recording.
    private readonly Dictionary<string, Counter> _totals = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastLiveWrite = DateTime.UtcNow;
    private TraceEventSession? _session;
    private DateTime _lastCompact = DateTime.MinValue;

    private sealed class Counter
    {
        public long Sent;
        public long Received;
    }

    public NetworkCollector()
    {
        _relayPorts = new RelayPorts(pid => ProxyRelays.IsRelay(_resolver.Resolve(pid).Path));
        RefreshTunnelAddresses();
        NetworkChange.NetworkAddressChanged += (_, _) => RefreshTunnelAddresses();
    }

    private void RefreshTunnelAddresses()
    {
        try
        {
            _tunnelAddresses = NetworkAdapters.GetTunnelAddresses();
        }
        catch (Exception ex)
        {
            Log.Error("Reading the tunnel adapters failed", ex);
        }
    }

    /// <summary>Blocks until <paramref name="cancellation"/> fires or the ETW session stops.</summary>
    public void Run(CancellationToken cancellation)
    {
        RepairOldData();
        _session = CreateSession();
        Subscribe(_session);
        Log.Info($"ETW session '{_session.SessionName}' started.");

        using var stopRegistration = cancellation.Register(() => _session.Dispose());
        var flushThread = new Thread(() => FlushLoop(cancellation)) { IsBackground = true, Name = "Flush" };
        flushThread.Start();
        var liveThread = new Thread(() => LiveLoop(cancellation)) { IsBackground = true, Name = "Live" };
        liveThread.Start();

        // Process() delivers events on this thread until the session is stopped.
        _session.Source.Process();

        if (cancellation.IsCancellationRequested)
            flushThread.Join(TimeSpan.FromSeconds(30));
        Flush();
        if (!cancellation.IsCancellationRequested)
            throw new InvalidOperationException("The ETW session stopped unexpectedly.");
    }

    private static TraceEventSession CreateSession()
    {
        const KernelTraceEventParser.Keywords keywords =
            KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process;
        try
        {
            // Windows 8+ allows kernel events in a session with any name,
            // so we do not block other tools that use "NT Kernel Logger".
            var session = new TraceEventSession(SessionName) { StopOnDispose = true };
            session.EnableKernelProvider(keywords);
            return session;
        }
        catch (Exception ex)
        {
            Log.Error("Named kernel session failed, falling back to NT Kernel Logger", ex);
            var session = new TraceEventSession(KernelTraceEventParser.KernelSessionName) { StopOnDispose = true };
            session.EnableKernelProvider(keywords);
            return session;
        }
    }

    private void Subscribe(TraceEventSession session)
    {
        var kernel = session.Source.Kernel;

        kernel.TcpIpSend += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: true);
        kernel.TcpIpRecv += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: false);
        kernel.TcpIpSendIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: true);
        kernel.TcpIpRecvIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: false);
        kernel.UdpIpSend += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: true);
        kernel.UdpIpRecv += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: false);
        kernel.UdpIpSendIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: true);
        kernel.UdpIpRecvIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.sport, e.dport, e.size, sent: false);

        // A new process may reuse the PID of an old one: drop the cached name.
        kernel.ProcessStart += e => _resolver.Forget(e.ProcessID);
    }

    private void Add(int pid, IPAddress? source, IPAddress? destination, int sourcePort, int destinationPort, int size, bool sent)
    {
        if (size <= 0)
            return;

        var app = _resolver.Resolve(pid);
        bool relay = ProxyRelays.IsRelay(app.Path);
        bool tunneled;
        if ((source is not null && IPAddress.IsLoopback(source)) ||
            (destination is not null && IPAddress.IsLoopback(destination)))
        {
            // Traffic that stays on the PC is skipped, except an app talking to a local proxy:
            // that is the app's internet traffic, and the relay's matching bytes are taken off below.
            if (relay || !(_relayPorts.Contains(sourcePort) || _relayPorts.Contains(destinationPort)))
                return;
            tunneled = true;
        }
        else
        {
            var tunnel = _tunnelAddresses;
            tunneled = !relay && tunnel.Count > 0 &&
                       ((source is not null && tunnel.Contains(source)) ||
                        (destination is not null && tunnel.Contains(destination)));
        }

        long minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

        lock (_pendingGate)
        {
            var counter = GetCounter(_pending, (minute, app));
            var live = GetCounter(_live, app.Path);
            var total = GetCounter(_totals, app.Path);
            Counter? viaRelay = null, liveViaRelay = null;
            if (tunneled)
            {
                viaRelay = GetCounter(_pendingTunneled, minute);
                liveViaRelay = _liveTunneled;
            }
            if (sent)
            {
                counter.Sent += size;
                live.Sent += size;
                total.Sent += size;
                if (viaRelay is not null)
                {
                    viaRelay.Sent += size;
                    liveViaRelay!.Sent += size;
                }
            }
            else
            {
                counter.Received += size;
                live.Received += size;
                total.Received += size;
                if (viaRelay is not null)
                {
                    viaRelay.Received += size;
                    liveViaRelay!.Received += size;
                }
            }
        }
    }

    private static Counter GetCounter<TKey>(Dictionary<TKey, Counter> counters, TKey key) where TKey : notnull
    {
        if (!counters.TryGetValue(key, out var counter))
        {
            counter = new Counter();
            counters[key] = counter;
        }
        return counter;
    }

    /// <summary>
    /// Takes the bytes apps sent through a relay off the relays' own counters (each direction on its own,
    /// never below zero), shared between the relays by their size. Returns what was taken from each.
    /// </summary>
    private static (long Sent, long Received)[] DeductTunneled(IReadOnlyList<Counter> relays, Counter tunneled)
    {
        var taken = new (long Sent, long Received)[relays.Count];
        long relaySent = relays.Sum(r => r.Sent);
        long relayReceived = relays.Sum(r => r.Received);
        long takeSent = Math.Min(tunneled.Sent, relaySent);
        long takeReceived = Math.Min(tunneled.Received, relayReceived);
        for (int i = 0; i < relays.Count; i++)
        {
            long s = relaySent > 0 ? (long)((double)takeSent * relays[i].Sent / relaySent) : 0;
            long r = relayReceived > 0 ? (long)((double)takeReceived * relays[i].Received / relayReceived) : 0;
            s = Math.Min(s, relays[i].Sent);
            r = Math.Min(r, relays[i].Received);
            relays[i].Sent -= s;
            relays[i].Received -= r;
            taken[i] = (s, r);
        }
        return taken;
    }

    /// <summary>
    /// Every half second: writes the speed of each app and its running totals.
    /// Every app seen since start is listed (idle ones with speed 0), so a reader can always
    /// tell how many bytes an app moved between two readings.
    /// </summary>
    private void LiveLoop(CancellationToken cancellation)
    {
        while (!cancellation.WaitHandle.WaitOne(LiveInterval))
        {
            Dictionary<string, Counter> batch;
            List<(string Path, long Sent, long Received)> totals;
            lock (_pendingGate)
            {
                batch = _live;
                _live = new(StringComparer.OrdinalIgnoreCase);

                // Relays: keep only what they moved beyond the apps' tunneled traffic.
                var relayPaths = batch.Keys.Where(ProxyRelays.IsRelay).ToList();
                var taken = DeductTunneled(relayPaths.Select(p => batch[p]).ToList(), _liveTunneled);
                for (int i = 0; i < relayPaths.Count; i++)
                {
                    var total = _totals[relayPaths[i]];
                    total.Sent -= taken[i].Sent;
                    total.Received -= taken[i].Received;
                }
                _liveTunneled = new Counter();

                totals = _totals.Select(kv => (kv.Key, kv.Value.Sent, kv.Value.Received)).ToList();
            }

            var now = DateTime.UtcNow;
            double seconds = Math.Max(0.1, (now - _lastLiveWrite).TotalSeconds);
            _lastLiveWrite = now;
            try
            {
                LiveRates.Write(now, totals.Select(t =>
                {
                    batch.TryGetValue(t.Path, out var live);
                    return new AppRate(t.Path, (live?.Sent ?? 0) / seconds, (live?.Received ?? 0) / seconds, t.Sent, t.Received);
                }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The app may be reading the file at this moment: skip this write.
            }
        }
    }

    private void FlushLoop(CancellationToken cancellation)
    {
        while (!cancellation.WaitHandle.WaitOne(FlushInterval))
        {
            try
            {
                Flush();
                if (DateTime.UtcNow - _lastCompact > CompactInterval)
                {
                    lock (_dbGate)
                        _db.Compact(DateTime.UtcNow - KeepMinuteDetailFor);
                    _lastCompact = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Writing to the database failed", ex);
            }
        }
    }

    /// <summary>Moves the in-memory sums into the database.</summary>
    private void Flush()
    {
        Dictionary<(long Minute, AppIdentity App), Counter> batch;
        Dictionary<long, Counter> tunneled;
        lock (_pendingGate)
        {
            batch = _pending;
            _pending = new();
            tunneled = _pendingTunneled;
            _pendingTunneled = new();
        }

        foreach (var (minute, viaRelay) in tunneled)
        {
            var relays = batch.Where(kv => kv.Key.Minute == minute && ProxyRelays.IsRelay(kv.Key.App.Path))
                .Select(kv => kv.Value).ToList();
            DeductTunneled(relays, viaRelay);
        }

        lock (_dbGate)
        {
            var rows = new List<UsageRow>(batch.Count);
            foreach (var ((minute, app), counter) in batch)
                if (counter.Sent > 0 || counter.Received > 0)
                    rows.Add(new UsageRow(minute, GetAppId(app), counter.Sent, counter.Received));
            _db.AddUsage(rows);
            _db.SetHeartbeat(DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Once: data recorded before this version counted traffic through a TUN adapter twice
    /// (for the app and for the relay). Takes the double part off the relays. A backup is kept.
    /// </summary>
    private void RepairOldData()
    {
        try
        {
            lock (_dbGate)
            {
                var result = _db.RepairRelayDoubleCounting(ProxyRelays.IsRelay);
                if (result is not null)
                    Log.Info(result);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Repairing old data failed", ex);
        }
    }

    private long GetAppId(AppIdentity app)
    {
        if (!_appIds.TryGetValue(app.Path, out var id))
        {
            id = _db.GetOrCreateApp(app.Path, app.Name);
            _appIds[app.Path] = id;
        }
        return id;
    }

    public void Dispose()
    {
        _session?.Dispose();
        _db.Dispose();
    }
}
