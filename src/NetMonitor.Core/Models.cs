namespace NetMonitor.Core;

/// <summary>Total traffic of one application over a time range.</summary>
public sealed record AppUsage(long AppId, string Name, string Path, long BytesSent, long BytesReceived)
{
    public long Total => BytesSent + BytesReceived;
}

/// <summary>Traffic of one chart bucket (a minute up to a day), in local time.</summary>
public sealed record UsagePoint(DateTime LocalStart, long BytesSent, long BytesReceived);

/// <summary>One row the collector writes: bytes of one app during one minute.</summary>
public readonly record struct UsageRow(long Minute, long AppId, long BytesSent, long BytesReceived);

public enum BucketSize
{
    Minute,
    FiveMinutes,
    FifteenMinutes,
    Hour,
    Day,
}
