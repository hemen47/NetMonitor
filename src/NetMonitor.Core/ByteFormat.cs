namespace NetMonitor.Core;

/// <summary>Turns byte counts into human-readable text such as "12.4 MB".</summary>
public static class ByteFormat
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Format(long bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.##} {Units[unit]}";
    }

    public static string FormatRate(double bytesPerSecond) => Format((long)bytesPerSecond) + "/s";

    /// <summary>Picks one unit for a whole chart, based on its largest value.</summary>
    public static (double Divisor, string Unit) PickUnit(long maxBytes)
    {
        double divisor = 1;
        int unit = 0;
        while (maxBytes / divisor >= 1024 && unit < Units.Length - 1)
        {
            divisor *= 1024;
            unit++;
        }
        return (divisor, Units[unit]);
    }
}
