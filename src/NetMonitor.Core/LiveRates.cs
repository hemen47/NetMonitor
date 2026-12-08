using System.Globalization;
using System.Text;

namespace NetMonitor.Core;

/// <summary>Current speed of one application, in bytes per second.</summary>
public readonly record struct AppRate(string Path, double SentPerSecond, double ReceivedPerSecond);

/// <summary>
/// Per-application speed, shared through a small text file that the collector rewrites
/// every second (C:\ProgramData\NetMonitor\live.txt). Cheaper than the database for
/// data that only matters for a second.
///
/// Format: first line = Unix time in milliseconds of the sample,
/// then one line per active app: "sent/s TAB received/s TAB path".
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
            var parts = lines[i].Split('\t', 3);
            if (parts.Length == 3 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double sent) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double received))
            {
                result[parts[2]] = new AppRate(parts[2], sent, received);
            }
        }
        return result;
    }
}
