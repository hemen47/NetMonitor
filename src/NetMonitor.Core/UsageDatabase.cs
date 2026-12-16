using System.Globalization;
using Microsoft.Data.Sqlite;

namespace NetMonitor.Core;

/// <summary>
/// SQLite storage for traffic data.
///
/// Tables:
///   apps(id, path, name)             one row per executable
///   usage(minute, app_id, sent, recv) bytes per app per minute (minute = Unix time / 60, UTC)
///   meta(key, value)                  collector heartbeat and other small values
///
/// Rows older than 30 days are merged into 15-minute rows to keep the file small.
/// </summary>
public sealed class UsageDatabase : IDisposable
{
    /// <summary>Smallest time step the reports use, and the step old data is merged into.</summary>
    private const int GranularityMinutes = 15;

    private readonly SqliteConnection _connection;

    private UsageDatabase(SqliteConnection connection) => _connection = connection;

    /// <summary>Opens (and creates if needed) the database for the collector.</summary>
    public static UsageDatabase OpenForWriting()
    {
        AppPaths.EnsureDataDirectory();
        var db = new UsageDatabase(Open(SqliteOpenMode.ReadWriteCreate));
        db.Execute("PRAGMA journal_mode=WAL;");
        db.Execute("PRAGMA synchronous=NORMAL;");
        db.Execute("""
            CREATE TABLE IF NOT EXISTS apps(
                id   INTEGER PRIMARY KEY,
                path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS usage(
                minute INTEGER NOT NULL,
                app_id INTEGER NOT NULL,
                sent   INTEGER NOT NULL DEFAULT 0,
                recv   INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(minute, app_id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS usage_by_app ON usage(app_id, minute);
            CREATE TABLE IF NOT EXISTS meta(
                key   TEXT PRIMARY KEY,
                value TEXT);
            """);
        return db;
    }

    /// <summary>Opens the database for the UI. Returns null if the collector has not created it yet.</summary>
    public static UsageDatabase? TryOpenForReading()
    {
        if (!File.Exists(AppPaths.DatabasePath))
            return null;
        try
        {
            return new UsageDatabase(Open(SqliteOpenMode.ReadWrite));
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    private static SqliteConnection Open(SqliteOpenMode mode)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DatabasePath,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 10,
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    // ---------------------------------------------------------------- writing (collector)

    public long GetOrCreateApp(string path, string name)
    {
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO apps(path, name) VALUES ($path, $name) ON CONFLICT(path) DO NOTHING;";
            insert.Parameters.AddWithValue("$path", path);
            insert.Parameters.AddWithValue("$name", name);
            insert.ExecuteNonQuery();
        }
        using var select = _connection.CreateCommand();
        select.CommandText = "SELECT id FROM apps WHERE path = $path;";
        select.Parameters.AddWithValue("$path", path);
        return (long)select.ExecuteScalar()!;
    }

    /// <summary>Adds byte counts to the per-minute totals, in one transaction.</summary>
    public void AddUsage(IReadOnlyCollection<UsageRow> rows)
    {
        if (rows.Count == 0)
            return;

        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO usage(minute, app_id, sent, recv) VALUES ($minute, $app, $sent, $recv)
            ON CONFLICT(minute, app_id) DO UPDATE SET sent = sent + excluded.sent, recv = recv + excluded.recv;
            """;
        var pMinute = cmd.Parameters.Add("$minute", SqliteType.Integer);
        var pApp = cmd.Parameters.Add("$app", SqliteType.Integer);
        var pSent = cmd.Parameters.Add("$sent", SqliteType.Integer);
        var pRecv = cmd.Parameters.Add("$recv", SqliteType.Integer);

        foreach (var row in rows)
        {
            pMinute.Value = row.Minute;
            pApp.Value = row.AppId;
            pSent.Value = row.BytesSent;
            pRecv.Value = row.BytesReceived;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void SetHeartbeat(DateTime utcNow) =>
        SetMeta("heartbeat", new DateTimeOffset(utcNow).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    /// <summary>Merges per-minute rows older than <paramref name="olderThanUtc"/> into 15-minute rows.</summary>
    public void Compact(DateTime olderThanUtc)
    {
        long cutoff = ToUnixMinute(olderThanUtc) / GranularityMinutes * GranularityMinutes;

        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO usage(minute, app_id, sent, recv)
                SELECT (minute / {GranularityMinutes}) * {GranularityMinutes}, app_id, SUM(sent), SUM(recv)
                FROM usage
                WHERE minute < $cutoff AND minute % {GranularityMinutes} <> 0
                GROUP BY 1, 2
            ON CONFLICT(minute, app_id) DO UPDATE SET sent = sent + excluded.sent, recv = recv + excluded.recv;
            DELETE FROM usage WHERE minute < $cutoff AND minute % {GranularityMinutes} <> 0;
            """;
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    // ---------------------------------------------------------------- reading (UI)

    /// <summary>Per-app totals between two local times (end exclusive), biggest first.</summary>
    public IReadOnlyList<AppUsage> GetAppTotals(DateTime fromLocal, DateTime toLocal)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT a.id, a.name, a.path, SUM(u.sent), SUM(u.recv)
            FROM usage u JOIN apps a ON a.id = u.app_id
            WHERE u.minute >= $from AND u.minute < $to
            GROUP BY a.id
            ORDER BY SUM(u.sent) + SUM(u.recv) DESC;
            """;
        cmd.Parameters.AddWithValue("$from", ToUnixMinute(fromLocal));
        cmd.Parameters.AddWithValue("$to", ToUnixMinute(toLocal));

        var result = new List<AppUsage>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new AppUsage(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4)));
        }
        return result;
    }

    /// <summary>
    /// Traffic per bucket (minute up to day) between two local times (end exclusive).
    /// Every bucket is returned, including empty ones. Pass an app id to show one app only.
    /// </summary>
    public IReadOnlyList<UsagePoint> GetSeries(DateTime fromLocal, DateTime toLocal, BucketSize bucket, long? appId = null)
    {
        // Pre-fill every bucket with zero so the chart has no gaps.
        var buckets = new SortedDictionary<DateTime, (long Sent, long Received)>();
        for (var t = BucketStart(fromLocal, bucket); t < toLocal; t = NextBucket(t, bucket))
            buckets[t] = (0, 0);

        // Buckets shorter than 15 minutes need the per-minute rows; longer ones can be summed per 15 minutes first.
        int group = bucket is BucketSize.Minute or BucketSize.FiveMinutes ? 1 : GranularityMinutes;
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT minute / {group}, SUM(sent), SUM(recv)
            FROM usage
            WHERE minute >= $from AND minute < $to {(appId is null ? "" : "AND app_id = $app")}
            GROUP BY minute / {group};
            """;
        cmd.Parameters.AddWithValue("$from", ToUnixMinute(fromLocal));
        cmd.Parameters.AddWithValue("$to", ToUnixMinute(toLocal));
        if (appId is not null)
            cmd.Parameters.AddWithValue("$app", appId.Value);

        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var local = DateTime.UnixEpoch.AddMinutes(reader.GetInt64(0) * group).ToLocalTime();
                var key = BucketStart(local, bucket);
                if (buckets.TryGetValue(key, out var current))
                    buckets[key] = (current.Sent + reader.GetInt64(1), current.Received + reader.GetInt64(2));
            }
        }

        return buckets.Select(kv => new UsagePoint(kv.Key, kv.Value.Sent, kv.Value.Received)).ToList();
    }

    /// <summary>Every known app, keyed by exe path: its id and display name.</summary>
    public Dictionary<string, (long Id, string Name)> GetApps()
    {
        var result = new Dictionary<string, (long Id, string Name)>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, path, name FROM apps;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result[reader.GetString(1)] = (reader.GetInt64(0), reader.GetString(2));
        return result;
    }

    /// <summary>Last time the collector wrote data, or null if never.</summary>
    public DateTime? GetHeartbeatUtc()
    {
        var value = GetMeta("heartbeat");
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;
    }

    // ---------------------------------------------------------------- helpers

    public static long ToUnixMinute(DateTime time) =>
        new DateTimeOffset(time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime()).ToUnixTimeSeconds() / 60;

    private static DateTime BucketStart(DateTime local, BucketSize bucket) => bucket switch
    {
        BucketSize.Minute => new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0),
        BucketSize.FiveMinutes => new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute / 5 * 5, 0),
        BucketSize.FifteenMinutes => new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute / 15 * 15, 0),
        BucketSize.Hour => new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0),
        _ => local.Date,
    };

    private static DateTime NextBucket(DateTime start, BucketSize bucket) => bucket switch
    {
        BucketSize.Minute => start.AddMinutes(1),
        BucketSize.FiveMinutes => start.AddMinutes(5),
        BucketSize.FifteenMinutes => start.AddMinutes(15),
        BucketSize.Hour => start.AddHours(1),
        _ => start.AddDays(1),
    };

    private void SetMeta(string key, string value)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    private string? GetMeta(string key)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private void Execute(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _connection.Dispose();
}
