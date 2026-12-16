using System.Net;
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
    private readonly Dictionary<string, long> _appIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pendingGate = new();
    private readonly object _dbGate = new();

    private Dictionary<(long Minute, AppIdentity App), Counter> _pending = new();
    private Dictionary<string, Counter> _live = new(StringComparer.OrdinalIgnoreCase);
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

    /// <summary>Blocks until <paramref name="cancellation"/> fires or the ETW session stops.</summary>
    public void Run(CancellationToken cancellation)
    {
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

        kernel.TcpIpSend += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: true);
        kernel.TcpIpRecv += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: false);
        kernel.TcpIpSendIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: true);
        kernel.TcpIpRecvIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: false);
        kernel.UdpIpSend += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: true);
        kernel.UdpIpRecv += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: false);
        kernel.UdpIpSendIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: true);
        kernel.UdpIpRecvIPV6 += e => Add(e.ProcessID, e.saddr, e.daddr, e.size, sent: false);

        // A new process may reuse the PID of an old one: drop the cached name.
        kernel.ProcessStart += e => _resolver.Forget(e.ProcessID);
    }

    private void Add(int pid, IPAddress? source, IPAddress? destination, int size, bool sent)
    {
        if (size <= 0)
            return;
        // Skip traffic that never leaves the PC (127.0.0.1, ::1).
        if ((source is not null && IPAddress.IsLoopback(source)) ||
            (destination is not null && IPAddress.IsLoopback(destination)))
            return;

        var app = _resolver.Resolve(pid);
        long minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

        lock (_pendingGate)
        {
            if (!_pending.TryGetValue((minute, app), out var counter))
            {
                counter = new Counter();
                _pending[(minute, app)] = counter;
            }
            if (!_live.TryGetValue(app.Path, out var live))
            {
                live = new Counter();
                _live[app.Path] = live;
            }
            if (!_totals.TryGetValue(app.Path, out var total))
            {
                total = new Counter();
                _totals[app.Path] = total;
            }
            if (sent)
            {
                counter.Sent += size;
                live.Sent += size;
                total.Sent += size;
            }
            else
            {
                counter.Received += size;
                live.Received += size;
                total.Received += size;
            }
        }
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
        lock (_pendingGate)
        {
            batch = _pending;
            _pending = new();
        }

        lock (_dbGate)
        {
            var rows = new List<UsageRow>(batch.Count);
            foreach (var ((minute, app), counter) in batch)
                rows.Add(new UsageRow(minute, GetAppId(app), counter.Sent, counter.Received));
            _db.AddUsage(rows);
            _db.SetHeartbeat(DateTime.UtcNow);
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
