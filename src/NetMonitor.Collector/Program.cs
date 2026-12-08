using System.Security.Principal;
using NetMonitor.Collector;

// Entry point of the background collector.
// Exit codes: 0 = stopped normally, 1 = already running, 2 = not elevated, 3 = crashed.

using var singleInstance = new Mutex(initiallyOwned: true, @"Global\NetMonitorCollector", out bool isFirstInstance);
if (!isFirstInstance)
{
    Log.Info("Another collector is already running. Exiting.");
    return 1;
}

using (var identity = WindowsIdentity.GetCurrent())
{
    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
    {
        Log.Error("The collector must run as administrator (ETW kernel events need it).");
        return 2;
    }
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // let Run() flush before exiting
    cancellation.Cancel();
};

Log.Info($"Collector starting (PID {Environment.ProcessId}).");
try
{
    using var collector = new NetworkCollector();
    collector.Run(cancellation.Token);
    Log.Info("Collector stopped.");
    return 0;
}
catch (Exception ex)
{
    Log.Error("Collector crashed", ex);
    return 3;
}
