using System.Security.AccessControl;
using System.Security.Principal;

namespace NetMonitor.Core;

/// <summary>
/// Well-known file locations. Data lives in C:\ProgramData\NetMonitor so that the
/// collector (running as SYSTEM) and the UI (running as you) can both reach it.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// C:\ProgramData\NetMonitor, or the folder in the NETMONITOR_DATA_DIR environment
    /// variable (handy for testing with a throw-away database).
    /// </summary>
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("NETMONITOR_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetMonitor");

    public static string DatabasePath => Path.Combine(DataDirectory, "usage.db");

    public static string CollectorLogPath => Path.Combine(DataDirectory, "collector.log");

    /// <summary>
    /// Creates the data folder and lets normal users modify files in it.
    /// SQLite in WAL mode needs write access to its "-shm" file even for readers,
    /// so the non-elevated UI must be able to write there.
    /// </summary>
    public static void EnsureDataDirectory()
    {
        var dir = Directory.CreateDirectory(DataDirectory);
        try
        {
            var security = dir.GetAccessControl();
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                users,
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dir.SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // Not elevated: keep whatever permissions the folder already has.
        }
    }
}
