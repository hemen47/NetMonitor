using System.Runtime.InteropServices;

namespace NetMonitor.Collector;

/// <summary>
/// TCP ports on which proxy relays (xray, sing-box, ...) listen, e.g. 10808 for v2rayN.
/// An app connected to 127.0.0.1 on one of these ports sends its traffic through the proxy.
/// Refreshed every few seconds from the Windows TCP table.
/// </summary>
internal sealed class RelayPorts
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private readonly Func<int, bool> _isRelayPid;
    private volatile HashSet<int> _ports = new();
    private DateTime _lastRefresh = DateTime.MinValue;
    private readonly object _gate = new();

    /// <param name="isRelayPid">Tells whether a process id belongs to a relay.</param>
    public RelayPorts(Func<int, bool> isRelayPid) => _isRelayPid = isRelayPid;

    public bool Contains(int port)
    {
        RefreshIfStale();
        return _ports.Contains(port);
    }

    private void RefreshIfStale()
    {
        if (DateTime.UtcNow - _lastRefresh < RefreshInterval)
            return;
        lock (_gate)
        {
            if (DateTime.UtcNow - _lastRefresh < RefreshInterval)
                return;
            _lastRefresh = DateTime.UtcNow;
            try
            {
                var ports = new HashSet<int>();
                foreach (var (port, pid) in ReadListeners(AfInet).Concat(ReadListeners(AfInet6)))
                    if (_isRelayPid(pid))
                        ports.Add(port);
                _ports = ports;
            }
            catch (Exception ex)
            {
                Log.Error("Reading the TCP listener table failed", ex);
            }
        }
    }

    // ---------------------------------------------------------------- Win32

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    /// <summary>Listening TCP sockets as (local port, owning process id).</summary>
    private static List<(int Port, int Pid)> ReadListeners(int family)
    {
        var result = new List<(int, int)>();
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0) != 0)
                return result;

            int count = Marshal.ReadInt32(buffer);
            // MIB_TCPROW_OWNER_PID: state, local addr, local port, remote addr, remote port, pid (6 x 4 bytes).
            // MIB_TCP6ROW_OWNER_PID: local addr (16), scope (4), local port, remote addr (16), scope, remote port, state, pid.
            int rowSize = family == AfInet ? 24 : 56;
            int portOffset = family == AfInet ? 8 : 20;
            int pidOffset = family == AfInet ? 20 : 52;
            for (int i = 0; i < count; i++)
            {
                IntPtr row = buffer + 4 + i * rowSize;
                int rawPort = Marshal.ReadInt32(row + portOffset);
                int port = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF); // network byte order
                result.Add((port, Marshal.ReadInt32(row + pidOffset)));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
}
