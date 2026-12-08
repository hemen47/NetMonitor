using NetMonitor.Core;

namespace NetMonitor.Collector;

/// <summary>Minimal log: writes to the console and to C:\ProgramData\NetMonitor\collector.log.</summary>
internal static class Log
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}";
        lock (Gate)
        {
            Console.WriteLine(line);
            try
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                var path = AppPaths.CollectorLogPath;
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // Logging must never stop the collector.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
