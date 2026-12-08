using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NetMonitor.Collector;

/// <summary>An application as stored in the database: its exe path and a display name.</summary>
internal sealed record AppIdentity(string Path, string Name);

/// <summary>
/// Maps a process id (PID) to the application that owns it, with a cache.
/// ETW events only carry the PID, and processes may exit soon after sending data,
/// so lookups are cached until Windows reuses the PID for a new process.
/// </summary>
internal sealed class ProcessResolver
{
    private static readonly AppIdentity SystemApp = new("System", "System");

    private readonly Dictionary<int, AppIdentity> _cache = new();
    private readonly Dictionary<string, string> _namesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public AppIdentity Resolve(int pid)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(pid, out var app))
                return app;
            app = Lookup(pid);
            _cache[pid] = app;
            return app;
        }
    }

    /// <summary>Call when a new process starts: its PID may have belonged to another app before.</summary>
    public void Forget(int pid)
    {
        lock (_gate)
            _cache.Remove(pid);
    }

    private AppIdentity Lookup(int pid)
    {
        if (pid is 0 or 4)
            return SystemApp;

        var path = QueryImagePath(pid);
        if (path is not null)
            return new AppIdentity(path, DisplayName(path));

        try
        {
            using var process = Process.GetProcessById(pid);
            return new AppIdentity("process:" + process.ProcessName, process.ProcessName);
        }
        catch (ArgumentException)
        {
            // Process already exited.
        }
        catch (InvalidOperationException)
        {
        }
        return new AppIdentity("unknown", "Unknown (exited processes)");
    }

    /// <summary>Uses the exe's "File description" (e.g. "Google Chrome"), else its file name.</summary>
    private string DisplayName(string path)
    {
        if (_namesByPath.TryGetValue(path, out var name))
            return name;
        try
        {
            name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
        }
        catch (FileNotFoundException)
        {
            name = null;
        }
        if (string.IsNullOrWhiteSpace(name))
            name = System.IO.Path.GetFileNameWithoutExtension(path);
        _namesByPath[path] = name;
        return name;
    }

    // ---------------------------------------------------------------- Win32

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static string? QueryImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
