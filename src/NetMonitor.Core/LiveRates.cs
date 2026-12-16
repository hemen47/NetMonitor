using System.Globalization;
using System.Text;

namespace NetMonitor.Core;

/// <summary>
/// Current speed of one application, in bytes per second, and the bytes it has sent and
/// received since the collector started (used to measure a recording exactly).
/// </summary>
public readonly record struct AppRate(string Path, double SentPerSecond, double ReceivedPerSecond,
    long TotalSent = 0, long TotalReceived = 0)
{
    public bool IsActive => SentPerSecond >= 1 || ReceivedPerSecond >= 1;
}

/// <summary>
/// Per-application speed, shared through a small text file that the collector rewrites
/// every half second (C:\ProgramData\NetMonitor\live.txt). Cheaper than the database for
/// data that only matters for a moment.
///
/// Format: first line = Unix time in milliseconds of the sample,
/// then one line per app seen since the collector started:
/// "sent/s TAB received/s TAB total sent TAB total received TAB path".
/// The older 3-column form "sent/s TAB received/s TAB path" is still read (totals = 0).
/// </summary>
public static class LiveRates
{
    public static string FilePath => Path.Combine(AppPaths.DataDirectory, "live.txt");

    /// <summary>Writes the file in one step (temp file + rename), so readers never see half a file.</summary>
    public static void Write(DateTime utcNow, IEnumerable<AppRate> rates)
    {
        var text = new StringBuilder();
        text.Append(new DateTimeOffset(utcNow).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var rate in rates)
        {
            text.Append(rate.SentPerSecond.ToString("0", CultureInfo.InvariantCulture)).Append('\t')
                .Append(rate.ReceivedPerSecond.ToString("0", CultureInfo.InvariantCulture)).Append('\t')
                .Append(rate.TotalSent.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(rate.TotalReceived.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(rate.Path).Append('\n');
        }

        string temp = FilePath + ".tmp";
        File.WriteAllText(temp, text.ToString());
        File.Move(temp, FilePath, overwrite: true);
    }

    /// <summary>
    /// Reads the latest rates, keyed by exe path. Empty if the file is missing, busy,
    /// or older than <paramref name="maxAge"/> (collector stopped).
    /// </summary>
    public static Dictionary<string, AppRate> Read(TimeSpan maxAge)
    {
        var result = new Dictionary<string, AppRate>(StringComparer.OrdinalIgnoreCase);
        string[] lines;
        try
        {
            lines = File.ReadAllLines(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        if (lines.Length == 0 ||
            !long.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms) ||
            DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(ms) > maxAge)
            return result;

        for (int i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Split('\t', 5);
            if (parts.Length < 3 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double sent) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double received))
                continue;

            if (parts.Length == 5 &&
                long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long totalSent) &&
                long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long totalReceived))
            {
                result[parts[4]] = new AppRate(parts[4], sent, received, totalSent, totalReceived);
            }
            else
            {
                // Old format: the path is the third column and may contain no tab.
                string path = string.Join('\t', parts.Skip(2));
                result[path] = new AppRate(path, sent, received);
            }
        }
        return result;
    }
}
