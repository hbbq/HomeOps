using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexQuotaOptions
{
    internal const string Section = "Operations:CodexAnalytics:Quota";
    public string DatabasePath { get; set; } = "";
}

internal sealed record CodexQuotaImportCheckpoint(long Offset, long FileSize, long WrittenTicks,
    string? PrefixHash, string? AnchorHash, bool SkipLine = false, bool HadMalformedRows = false);

internal sealed class CodexQuotaStore
{
    internal const string LegacyScope = "legacyLocalSignIn";
    internal const string HomeOpsImport = "homeOpsHistory";
    internal const string AgentImport = "agentControllerHistory";
    private const int ReadLimit = 60_000;
    private static readonly TimeSpan LiveHeartbeat = TimeSpan.FromMinutes(15);
    private readonly string path;
    private readonly object gate = new();
    private volatile bool initialized;

    public CodexQuotaStore(IOptions<CodexQuotaOptions> quotaOptions, IOptions<CodexAnalyticsOptions> analyticsOptions,
        IHostEnvironment environment)
    {
        var usagePath = Path.GetFullPath(analyticsOptions.Value.DatabasePath, environment.ContentRootPath);
        var configured = quotaOptions.Value.DatabasePath;
        path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Path.GetDirectoryName(usagePath)!, Path.GetFileNameWithoutExtension(usagePath) + "-quota.sqlite")
            : Path.GetFullPath(configured, environment.ContentRootPath);
        var webRoot = Path.Combine(environment.ContentRootPath, "wwwroot");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(path, usagePath, comparison) || Under(path, webRoot) ||
            environment is IWebHostEnvironment web && web.WebRootPath is { Length: > 0 } root && Under(path, root))
            throw new InvalidOperationException("The quota history needs its own database outside the web root.");
    }

    internal CodexQuotaHistory Read(DateTimeOffset from, DateTimeOffset to)
    {
        var points = new List<CodexQuotaPoint>();
        var reasons = new List<string>();
        using var db = OpenReady();
        using var snapshot = db.BeginTransaction(deferred: true);
        using var command = Command(db, snapshot, """
            SELECT at,source,scope,window_id,minutes,used,reset_at,balance,unlimited,banked,duration_evidence,
                has_credits,ordinary_usage FROM quota_points
            WHERE at >= $from AND at < $to
            ORDER BY at DESC,source,scope,window_id LIMIT $limit
            """, ("$from", from.AddDays(-14).UtcTicks), ("$to", to.AddDays(8).UtcTicks), ("$limit", ReadLimit + 1));
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (points.Count == ReadLimit)
                {
                    reasons.Add("pointLimit");
                    break;
                }
                points.Add(new(Date(reader, 0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    OptionalInt(reader, 4), ParseDecimal(reader.GetString(5)), OptionalDate(reader, 6),
                    reader.IsDBNull(7) ? null : ParseDecimal(reader.GetString(7)), OptionalBool(reader, 8),
                    OptionalInt(reader, 9), reader.GetString(10), OptionalBool(reader, 11), OptionalBool(reader, 12)));
            }
        }

        // A v1 HomeOps point has only a bucket ID. A matching provider reset and a unique
        // duration can identify its window, while the point's historical account remains unknown.
        var known = points.Where(point => point.WindowMinutes is not null).ToLookup(point => Signature(point));
        var direct = points.Where(point => point.AccountScope != LegacyScope)
            .Select(point => Fingerprint(point)).ToHashSet();
        var normalized = points.Where(point => point.AccountScope != LegacyScope || !direct.Contains(Fingerprint(point)))
            .Select(point => Enrich(point, known)).Where(point => point.Timestamp < to)
            .OrderBy(point => point.Timestamp).ThenBy(point => point.WindowId, StringComparer.Ordinal)
            .ThenBy(point => point.Source, StringComparer.Ordinal).ThenBy(point => point.AccountScope, StringComparer.Ordinal).ToArray();
        var selected = normalized.Where(point => point.Timestamp >= from).ToArray();

        command.Parameters.Clear();
        command.CommandText = "SELECT import_id, reason FROM quota_imports ORDER BY import_id";
        var imported = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                imported.Add(reader.GetString(0));
                if (!reader.IsDBNull(1)) reasons.Add(reader.GetString(1));
            }
        }
        if (!imported.Contains(HomeOpsImport)) reasons.Add("homeOpsHistoryPending");
        if (!imported.Contains(AgentImport)) reasons.Add("agentControllerHistoryPending");
        if (selected.Any(point => point.WindowMinutes is null)) reasons.Add("windowDurationUnknown");
        if (selected.Any(point => point.AccountScope is LegacyScope or "localSignIn")) reasons.Add("accountScopeUnknown");
        if (selected.Length == 0) reasons.Add("noObservations");
        var sources = selected.Select(point => point.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var coverage = selected.Length == 0 ? "unknown" : reasons.Count == 0 ? "observed" : "partial";
        return new(selected, CodexQuotaTransitions.Detect(normalized).Where(change => change.After.Timestamp >= from).ToArray(),
            new(coverage, sources, reasons.Distinct(StringComparer.Ordinal).ToArray()));
    }

    private static (string Window, DateTimeOffset? Reset) Signature(CodexQuotaPoint point) => (point.WindowId, point.ResetsAt);
    private static (DateTimeOffset At, string Source, string Window, decimal Used, DateTimeOffset? Reset)
        Fingerprint(CodexQuotaPoint point) => (point.Timestamp, point.Source, point.WindowId, point.UsedPercent, point.ResetsAt);

    private static CodexQuotaPoint Enrich(CodexQuotaPoint point,
        ILookup<(string Window, DateTimeOffset? Reset), CodexQuotaPoint> known)
    {
        if (point.WindowMinutes is not null || point.ResetsAt is null || point.AccountScope != LegacyScope) return point;
        var candidates = known[Signature(point)].Where(sample =>
            (sample.Timestamp - point.Timestamp).Duration() <= TimeSpan.FromDays(7) &&
            point.Timestamp >= point.ResetsAt.Value.AddMinutes(-sample.WindowMinutes!.Value - 5) &&
            point.Timestamp <= point.ResetsAt.Value.AddMinutes(5))
            .Select(sample => sample.WindowMinutes).Distinct().Take(2).ToArray();
        return candidates.Length == 1
            ? point with { WindowMinutes = candidates[0], DurationEvidence = "matchingSchedule" }
            : point;
    }

    internal CodexQuotaImportCheckpoint? GetCheckpoint(string key)
    {
        using var db = OpenReady();
        using var command = Command(db, null, "SELECT checkpoint FROM quota_imports WHERE import_id=$id", ("$id", key));
        if (command.ExecuteScalar() is not string value) return null;
        try { return JsonSerializer.Deserialize<CodexQuotaImportCheckpoint>(value); }
        catch (JsonException) { return null; }
    }

    internal void Import(string key, IReadOnlyCollection<CodexQuotaPoint> points, CodexQuotaImportCheckpoint? checkpoint,
        string? reason, DateTimeOffset now)
    {
        EnsureInitialized();
        lock (gate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            Write(db, transaction, points, now, false);
            using var progress = Command(db, transaction, """
                INSERT INTO quota_imports(import_id,checkpoint,reason) VALUES($id,$checkpoint,$reason)
                ON CONFLICT(import_id) DO UPDATE SET checkpoint=coalesce(excluded.checkpoint,quota_imports.checkpoint),
                    reason=excluded.reason
                """, ("$id", key), ("$checkpoint", checkpoint is null ? null : JsonSerializer.Serialize(checkpoint)),
                ("$reason", reason));
            progress.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    internal void Record(IReadOnlyCollection<CodexQuotaPoint> points, DateTimeOffset now)
    {
        if (points.Count == 0) return;
        EnsureInitialized();
        lock (gate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            Write(db, transaction, points, now, true);
            transaction.Commit();
        }
    }

    internal void Retain(DateTimeOffset now)
    {
        EnsureInitialized();
        lock (gate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var command = Command(db, null, "DELETE FROM quota_points WHERE at < $before", ("$before", now.AddMonths(-24).UtcTicks));
            command.ExecuteNonQuery();
        }
    }

    private static void Write(SqliteConnection db, SqliteTransaction transaction, IReadOnlyCollection<CodexQuotaPoint> points,
        DateTimeOffset now, bool live)
    {
        using var previous = Command(db, transaction, """
            SELECT at,minutes,used,reset_at,balance,unlimited,banked,has_credits,ordinary_usage
            FROM quota_points WHERE source=$source AND scope=$scope AND window_id=$id AND at<=$at
            ORDER BY at DESC LIMIT 1
            """, ("$source", ""), ("$scope", ""), ("$id", ""), ("$at", 0L));
        using var insert = Command(db, transaction, """
            INSERT INTO quota_points(at,source,scope,window_id,minutes,used,reset_at,balance,unlimited,banked,
                duration_evidence,has_credits,ordinary_usage)
            VALUES($at,$source,$scope,$id,$minutes,$used,$reset,$balance,$unlimited,$banked,$evidence,$has,$ordinary)
            ON CONFLICT(scope,source,window_id,at) DO UPDATE SET
                minutes=coalesce(quota_points.minutes,excluded.minutes),
                duration_evidence=CASE WHEN quota_points.minutes IS NULL THEN excluded.duration_evidence ELSE quota_points.duration_evidence END,
                reset_at=coalesce(quota_points.reset_at,excluded.reset_at), balance=coalesce(quota_points.balance,excluded.balance),
                unlimited=coalesce(quota_points.unlimited,excluded.unlimited), banked=coalesce(quota_points.banked,excluded.banked),
                has_credits=coalesce(quota_points.has_credits,excluded.has_credits),
                ordinary_usage=coalesce(quota_points.ordinary_usage,excluded.ordinary_usage)
            """, ("$at", 0L), ("$source", ""), ("$scope", ""), ("$id", ""), ("$minutes", null), ("$used", ""),
            ("$reset", null), ("$balance", null), ("$unlimited", null), ("$banked", null), ("$evidence", ""),
            ("$has", null), ("$ordinary", null));

        var oldest = now.AddMonths(-24);
        foreach (var point in points)
        {
            if (point.Timestamp < oldest || point.Timestamp > now.AddMinutes(2)) continue;
            if (live && Unchanged(previous, point)) continue;
            Set(insert, "$at", point.Timestamp.UtcTicks);
            Set(insert, "$source", point.Source);
            Set(insert, "$scope", point.AccountScope);
            Set(insert, "$id", point.WindowId);
            Set(insert, "$minutes", point.WindowMinutes);
            Set(insert, "$used", point.UsedPercent.ToString(CultureInfo.InvariantCulture));
            Set(insert, "$reset", point.ResetsAt?.UtcTicks);
            Set(insert, "$balance", point.Balance?.ToString(CultureInfo.InvariantCulture));
            Set(insert, "$unlimited", point.Unlimited);
            Set(insert, "$banked", point.ResetCreditsAvailable);
            Set(insert, "$evidence", point.DurationEvidence);
            Set(insert, "$has", point.HasCredits);
            Set(insert, "$ordinary", point.OrdinaryUsageAllowed);
            insert.ExecuteNonQuery();
        }
    }

    private static bool Unchanged(SqliteCommand previous, CodexQuotaPoint point)
    {
        Set(previous, "$source", point.Source);
        Set(previous, "$scope", point.AccountScope);
        Set(previous, "$id", point.WindowId);
        Set(previous, "$at", point.Timestamp.UtcTicks);
        using var reader = previous.ExecuteReader();
        return reader.Read() && point.Timestamp - Date(reader, 0) < LiveHeartbeat && OptionalInt(reader, 1) == point.WindowMinutes &&
            ParseDecimal(reader.GetString(2)) == point.UsedPercent &&
            CodexQuotaTransitions.SameSchedule(OptionalDate(reader, 3), point.ResetsAt) &&
            (reader.IsDBNull(4) ? null : (decimal?)ParseDecimal(reader.GetString(4))) == point.Balance &&
            OptionalBool(reader, 5) == point.Unlimited && OptionalInt(reader, 6) == point.ResetCreditsAvailable &&
            OptionalBool(reader, 7) == point.HasCredits && OptionalBool(reader, 8) == point.OrdinaryUsageAllowed;
    }

    private SqliteConnection OpenReady()
    {
        EnsureInitialized();
        return Open(SqliteOpenMode.ReadOnly);
    }

    private void EnsureInitialized()
    {
        if (initialized) return;
        lock (gate)
        {
            if (initialized) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!CodexLocalPath.IsDirectory(Path.GetDirectoryName(path)!) ||
                File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("The quota database location is unavailable.");
            SQLitePCL.Batteries_V2.Init();
            using var db = Open(SqliteOpenMode.ReadWriteCreate);
            using var command = Command(db, null, """
                PRAGMA journal_mode=WAL;
                PRAGMA journal_size_limit=4194304;
                CREATE TABLE IF NOT EXISTS quota_points(
                    at INTEGER NOT NULL, source TEXT NOT NULL, scope TEXT NOT NULL, window_id TEXT NOT NULL,
                    minutes INTEGER, used TEXT NOT NULL, reset_at INTEGER, balance TEXT, unlimited INTEGER, banked INTEGER,
                    duration_evidence TEXT NOT NULL, has_credits INTEGER, ordinary_usage INTEGER,
                    PRIMARY KEY(scope,source,window_id,at)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS quota_at ON quota_points(at);
                CREATE TABLE IF NOT EXISTS quota_imports(import_id TEXT PRIMARY KEY, checkpoint TEXT, reason TEXT);
                """);
            command.ExecuteNonQuery();
            initialized = true;
        }
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, DefaultTimeout = 2
        }.ToString());
        db.Open();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Set(SqliteCommand command, string name, object? value) =>
        command.Parameters[name].Value = value ?? DBNull.Value;

    private static DateTimeOffset Date(SqliteDataReader reader, int index) => new(reader.GetInt64(index), TimeSpan.Zero);
    private static DateTimeOffset? OptionalDate(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : Date(reader, index);
    private static int? OptionalInt(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
    private static bool? OptionalBool(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetBoolean(index);
    private static decimal ParseDecimal(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static bool Under(string candidate, string directory)
    {
        var relative = Path.GetRelativePath(directory, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
