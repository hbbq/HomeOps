using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexActivityThread(string Id, string? ParentId, string RootId, string Relation, string? Project,
    string? Role, DateTimeOffset? CreatedAt);
internal sealed record CodexActivityEvent(string ThreadId, CodexActivityLogEvent Event);
internal sealed record CodexActivityObservation(string Generation, DateTimeOffset At, string Coverage, string Scope,
    IReadOnlyList<CodexAnalyticsObservedState> Changes);
internal sealed record CodexActivityCoverage(string Status, string[] Reasons, long FilesPending, long FilesWithGap, bool Truncated);
internal sealed record CodexActivityRead(IReadOnlyList<CodexActivityThread> Threads, IReadOnlyList<CodexActivityEvent> Events,
    IReadOnlyList<CodexActivityObservation> Observations, CodexActivityCoverage Coverage);

internal sealed partial class CodexAnalyticsStore
{
    private const string UpgradeTo3 = """
        CREATE TABLE activity_events(
            thread_id TEXT NOT NULL COLLATE NOCASE REFERENCES threads(id), at_ms INTEGER NOT NULL,
            kind TEXT NOT NULL, event_key TEXT NOT NULL, turn_key TEXT, related_id TEXT COLLATE NOCASE,
            target TEXT, model TEXT, effort TEXT, requested_model TEXT, requested_effort TEXT, role TEXT,
            value INTEGER, evidence TEXT, needs_owned_turn INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(thread_id, at_ms, kind, event_key)
        ) WITHOUT ROWID;
        CREATE INDEX activity_event_time ON activity_events(at_ms);
        ALTER TABLE import_files ADD COLUMN activity_replay INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE import_files ADD COLUMN activity_scanned_ms INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE import_files ADD COLUMN activity_reason TEXT;
        ALTER TABLE import_files ADD COLUMN activity_issue TEXT;
        UPDATE import_files SET activity_replay=1, speed_cursor=NULL
        WHERE present=1 AND (cursor IS NOT NULL OR speed_replay=1)
            AND written_ms>=unixepoch('now','start of day','-90 days')*1000;
        """;

    private static void WriteActivity(SqliteConnection db, SqliteTransaction transaction, string owner,
        IReadOnlyList<CodexActivityLogEvent>? events, DateTimeOffset now)
    {
        if (events is not { Count: > 0 }) return;
        var oldest = now.UtcDateTime.Date.AddDays(-90);
        var latest = now.AddMinutes(1);
        using var insert = Command(db, transaction, """
            INSERT INTO activity_events(thread_id,at_ms,kind,event_key,turn_key,related_id,target,
                model,effort,requested_model,requested_effort,role,value,evidence,needs_owned_turn)
            VALUES($owner,$at,$kind,$key,$turn,$related,$target,$model,$effort,$requestedModel,$requestedEffort,$role,$value,$evidence,$needsOwnedTurn)
            ON CONFLICT(thread_id,at_ms,kind,event_key) DO NOTHING;
            """, ("$owner", owner), ("$at", 0L), ("$kind", ""), ("$key", ""), ("$turn", null),
            ("$related", null), ("$target", null), ("$model", null), ("$effort", null), ("$requestedModel", null),
            ("$requestedEffort", null), ("$role", null), ("$value", null), ("$evidence", null), ("$needsOwnedTurn", false));
        foreach (var item in events)
        {
            if (item.At.UtcDateTime < oldest || item.At > latest) continue;
            insert.Parameters["$at"].Value = item.At.ToUnixTimeMilliseconds();
            insert.Parameters["$kind"].Value = item.Kind;
            insert.Parameters["$key"].Value = ActivityKey(item.Key);
            insert.Parameters["$turn"].Value = item.TurnId is { } turn ? ActivityKey(turn) : DBNull.Value;
            insert.Parameters["$related"].Value = DbValue(item.RelatedId);
            insert.Parameters["$target"].Value = DbValue(item.Target);
            insert.Parameters["$model"].Value = DbValue(item.Model);
            insert.Parameters["$effort"].Value = DbValue(item.Effort);
            insert.Parameters["$requestedModel"].Value = DbValue(item.RequestedModel);
            insert.Parameters["$requestedEffort"].Value = DbValue(item.RequestedEffort);
            insert.Parameters["$role"].Value = DbValue(item.Role);
            insert.Parameters["$value"].Value = DbValue(item.Value);
            insert.Parameters["$evidence"].Value = DbValue(item.Evidence);
            insert.Parameters["$needsOwnedTurn"].Value = item.NeedsOwnedTurn;
            insert.ExecuteNonQuery();
        }
    }

    private static object DbValue(object? value) => value ?? DBNull.Value;
    private static string ActivityKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal static class CodexAgentActivityData
{
    private const int ObservationLimit = 12_000;
    private const int ObservationChangeLimit = 80_000;
    private const int RelatedThreadLimit = 10_000;

    internal static CodexActivityRead Read(CodexAnalyticsStore usage, CodexAnalyticsRange range,
        IReadOnlyDictionary<string, string> filters, string? rootId = null, int limit = 100_000)
    {
        using var connection = usage.OpenRead();
        using var transaction = connection.BeginTransaction(deferred: true);
        return Read(usage, connection, transaction, range, filters, rootId, limit);
    }

    internal static CodexActivityRead Read(CodexAnalyticsStore usage, SqliteConnection connection, SqliteTransaction transaction,
        CodexAnalyticsRange range, IReadOnlyDictionary<string, string> filters, string? rootId = null, int limit = 100_000)
    {
        var criteria = new Criteria(filters, rootId);
        var threads = new Dictionary<string, CodexActivityThread>(StringComparer.Ordinal);
        var events = ReadEvents(connection, transaction, range, criteria, threads, Math.Clamp(limit, 1, 100_000), out var truncated);
        var samples = ReadObservations(connection, transaction, range, criteria, threads, ref truncated);
        var related = events.Select(item => item.Event.RelatedId).Concat(threads.Values.SelectMany(thread => new[] { thread.ParentId, thread.RootId }))
            .Append(criteria.RootId).Where(id => id is not null).Distinct(StringComparer.Ordinal)
            .Where(id => !threads.ContainsKey(id!)).Take(RelatedThreadLimit + 1).ToArray();
        if (related.Length > RelatedThreadLimit) truncated = true;
        AddByPublicId(connection, transaction, related.Take(RelatedThreadLimit), threads);
        var coverage = ReadCoverage(connection, transaction, range, criteria,
            events.Any(item => item.Event.At >= range.From && item.Event.At < range.To), truncated);
        return new(threads.Values.OrderBy(thread => thread.CreatedAt).ThenBy(thread => thread.Id, StringComparer.Ordinal).ToArray(),
            events, samples, coverage);
    }

    private static List<CodexActivityEvent> ReadEvents(SqliteConnection db, SqliteTransaction snapshot, CodexAnalyticsRange range,
        Criteria criteria, Dictionary<string, CodexActivityThread> threads, int limit, out bool truncated)
    {
        using var command = Create(db, snapshot);
        var predicate = criteria.Add(command, "t");
        Add(command, "$start", range.From.AddHours(-24).ToUnixTimeMilliseconds());
        Add(command, "$end", range.To.AddHours(24).ToUnixTimeMilliseconds());
        Add(command, "$max", limit + 1);
        command.CommandText = $"""
            SELECT {ThreadColumns}, e.at_ms,e.kind,e.event_key,e.turn_key,e.related_id,
                e.model,e.effort,e.requested_model,e.requested_effort,e.role,e.value,e.evidence,e.target,e.needs_owned_turn
            FROM activity_events e JOIN threads t ON t.id=e.thread_id
            LEFT JOIN threads p ON p.id=t.parent_id LEFT JOIN threads r ON r.id=t.root_id
            WHERE e.at_ms>=$start AND e.at_ms<$end {predicate}
            ORDER BY e.at_ms,e.thread_id,e.kind,e.event_key LIMIT $max
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<CodexActivityEvent>();
        truncated = false;
        while (reader.Read())
        {
            if (rows.Count == limit) { truncated = true; break; }
            var owner = AddThread(threads, reader);
            var child = String(reader, 11) is { } raw ? CodexMonitorProjection.PublicId(raw) : null;
            var evidence = new CodexActivityLogEvent(reader.GetString(8), Timestamp(reader, 7), reader.GetString(9), String(reader, 10),
                child, String(reader, 12), String(reader, 13), String(reader, 14), String(reader, 15), String(reader, 16),
                reader.IsDBNull(17) ? null : reader.GetInt32(17), String(reader, 18), String(reader, 19), reader.GetBoolean(20));
            rows.Add(new(owner, evidence));
        }
        return rows;
    }

    private static List<CodexActivityObservation> ReadObservations(SqliteConnection db, SqliteTransaction snapshot,
        CodexAnalyticsRange range, Criteria criteria, Dictionary<string, CodexActivityThread> threads, ref bool truncated)
    {
        using var command = Create(db, snapshot);
        Add(command, "$start", range.From.AddMinutes(-2).ToUnixTimeMilliseconds());
        Add(command, "$end", range.To.AddMinutes(1).ToUnixTimeMilliseconds());
        Add(command, "$max", ObservationLimit + 1);
        command.CommandText = """
            SELECT generation,at_ms,coverage,scope FROM monitor_observations
            WHERE at_ms>=$start AND at_ms<$end ORDER BY at_ms,generation LIMIT $max;
            """;
        var points = new Dictionary<(string Generation, long At), CodexActivityObservation>();
        var changes = new Dictionary<(string Generation, long At), List<CodexAnalyticsObservedState>>();
        var firstByGeneration = new Dictionary<string, long>(StringComparer.Ordinal);
        long through = 0;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (points.Count == ObservationLimit) { truncated = true; break; }
                var generation = reader.GetString(0);
                through = reader.GetInt64(1);
                var key = (generation, through);
                firstByGeneration.TryAdd(generation, through);
                changes[key] = [];
                points[key] = new(generation, DateTimeOffset.FromUnixTimeMilliseconds(through), reader.GetString(2),
                    reader.GetString(3), changes[key]);
            }
        }
        if (points.Count == 0) return [];

        var predicate = criteria.Add(command, "t");
        Add(command, "$last", through);
        Add(command, "$changeMax", ObservationChangeLimit + 1);
        Add(command, "$firstByGeneration", System.Text.Json.JsonSerializer.Serialize(firstByGeneration));
        command.CommandText = $"""
            WITH prior AS (
                SELECT a.generation,a.public_id,max(a.at_ms) last_at,CAST(x.value AS INTEGER) first_at
                FROM json_each($firstByGeneration) x JOIN monitor_activity a
                    ON a.generation=x.key AND a.at_ms<CAST(x.value AS INTEGER)
                GROUP BY a.generation,a.public_id
            ),
            changes AS (
                SELECT a.generation,a.at_ms,a.public_id,a.status,a.activity,1 AS mark
                FROM monitor_observations o JOIN monitor_activity a ON a.generation=o.generation AND a.at_ms=o.at_ms
                WHERE o.at_ms>=$start AND o.at_ms<=$last
                UNION ALL
                SELECT a.generation,q.first_at,a.public_id,a.status,a.activity,0 AS mark
                FROM prior q JOIN monitor_activity a ON a.generation=q.generation AND a.at_ms=q.last_at AND a.public_id=q.public_id
            )
            SELECT c.generation,c.at_ms,c.public_id,c.status,c.activity,{ThreadColumns}
            FROM changes c
            LEFT JOIN threads t ON t.public_id=c.public_id
            LEFT JOIN threads p ON p.id=t.parent_id LEFT JOIN threads r ON r.id=t.root_id
            WHERE 1=1 {predicate}
            ORDER BY c.at_ms,c.generation,c.mark,c.public_id LIMIT $changeMax
            """;
        using (var reader = command.ExecuteReader())
        {
            int read = 0;
            while (reader.Read())
            {
                if (read++ == ObservationChangeLimit) { truncated = true; break; }
                var key = (reader.GetString(0), reader.GetInt64(1));
                if (!changes.TryGetValue(key, out var slot)) continue;
                if (!reader.IsDBNull(5)) AddThread(threads, reader, 5);
                var state = new CodexAnalyticsObservedState(reader.GetString(2), reader.GetString(3), String(reader, 4));
                var existing = slot.FindIndex(prior => prior.Id == state.Id);
                if (existing < 0) slot.Add(state);
                else slot[existing] = state;
            }
        }
        return points.Values.OrderBy(point => point.At).ThenBy(point => point.Generation, StringComparer.Ordinal).ToList();
    }

    private static CodexActivityCoverage ReadCoverage(SqliteConnection db, SqliteTransaction snapshot, CodexAnalyticsRange range,
        Criteria criteria, bool hasEvents, bool truncated)
    {
        var reasons = new List<string>();
        long files = 0, pending = 0, gaps = 0;
        using var command = Create(db, snapshot);
        var predicate = criteria.Add(command, "t");
        Add(command, "$from", range.From.ToUnixTimeMilliseconds());
        Add(command, "$to", range.To.ToUnixTimeMilliseconds());
        command.CommandText = $"""
            SELECT count(*),
                sum(f.present=1 AND (f.activity_replay=1 OR f.activity_scanned_ms<f.written_ms OR f.observed_size<>f.expected_size)),
                sum(f.activity_issue IS NOT NULL OR f.activity_reason IS NOT NULL OR ifnull(f.reason='fileUnavailable',0) OR
                    (f.present=0 AND (f.activity_replay=1 OR f.activity_scanned_ms<f.written_ms)))
            FROM import_files f LEFT JOIN threads t ON t.id=f.thread_id
            WHERE f.created_ms<$to AND f.written_ms>=$from AND (t.id IS NULL OR (1=1 {predicate}))
                AND (f.present=1 OR NOT EXISTS (
                    SELECT 1 FROM import_files live WHERE live.name_key=f.name_key AND live.present=1
                      AND live.activity_replay=0 AND live.activity_scanned_ms>=live.written_ms AND live.activity_reason IS NULL))
            """;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read() && reader.GetInt64(0) is > 0 and var count)
            {
                files = count;
                pending = reader.GetInt64(1);
                gaps = reader.GetInt64(2);
            }
        }
        if (pending > 0) reasons.Add("activityImportPending");
        if (gaps > 0) reasons.Add("activityLogGap");
        if (truncated) reasons.Add("activityQueryLimit");

        command.CommandText = """
            SELECT observed_ms,inventory_complete,inventory_reason,
                (SELECT min(created_ms) FROM import_files)
            FROM import_state WHERE id=1;
            """;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (!reader.GetBoolean(1)) reasons.Add(String(reader, 2) ?? "inventoryPending");
                if (reader.IsDBNull(3) || range.From < Timestamp(reader, 3)) reasons.Add("beforeAvailableHistory");
                if (reader.IsDBNull(0) || range.To > Timestamp(reader, 0)) reasons.Add("afterLastObservation");
                if (!reader.IsDBNull(0) && range.From.UtcDateTime.Date < Timestamp(reader, 0).UtcDateTime.Date.AddDays(-90))
                    reasons.Add("beforeActivityRetention");
            }
        }
        var status = reasons.Count == 0 && files > 0 ? "complete" : hasEvents ? "partial" : "unknown";
        if (!hasEvents && files == 0) reasons.Add("noActivityEvidence");
        return new(status, reasons.Distinct(StringComparer.Ordinal).ToArray(), pending, gaps, truncated);
    }

    private const string ThreadColumns = "t.public_id,p.public_id,r.public_id,t.relation,t.project,t.role,t.created_ms";

    private static void AddByPublicId(SqliteConnection db, SqliteTransaction transaction, IEnumerable<string?> ids,
        Dictionary<string, CodexActivityThread> threads)
    {
        var values = ids.ToArray();
        if (values.Length == 0) return;
        using var command = Create(db, transaction);
        Add(command, "$ids", System.Text.Json.JsonSerializer.Serialize(values));
        command.CommandText = $"""
            SELECT {ThreadColumns} FROM json_each($ids) x JOIN threads t ON t.public_id=x.value
            LEFT JOIN threads p ON p.id=t.parent_id LEFT JOIN threads r ON r.id=t.root_id
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read()) AddThread(threads, reader);
    }

    private static string AddThread(Dictionary<string, CodexActivityThread> threads, SqliteDataReader reader, int start = 0)
    {
        var id = reader.GetString(start);
        if (!threads.ContainsKey(id))
            threads.Add(id, new(id, String(reader, start + 1), String(reader, start + 2) ?? id, reader.GetString(start + 3),
                String(reader, start + 4), String(reader, start + 5), reader.IsDBNull(start + 6) ? null : Timestamp(reader, start + 6)));
        return id;
    }

    private static SqliteCommand Create(SqliteConnection db, SqliteTransaction transaction)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        return command;
    }

    private static void Add(SqliteCommand command, string name, object value) => command.Parameters.AddWithValue(name, value);
    private static DateTimeOffset Timestamp(SqliteDataReader reader, int index) => DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(index));
    private static string? String(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private sealed class Criteria(IReadOnlyDictionary<string, string> filters, string? rootId)
    {
        internal string? RootId { get; } = rootId ?? (filters.TryGetValue("root", out var filter) ? filter : null);

        internal string Add(SqliteCommand command, string alias)
        {
            var clauses = new List<string>();
            foreach (var key in new[] { "project", "role", "relation", "session" })
            {
                if (!filters.TryGetValue(key, out var value)) continue;
                var column = key == "session" ? "public_id" : key;
                CodexAgentActivityData.Add(command, "$" + key, value);
                clauses.Add(value == "unknown"
                    ? $" AND ({alias}.{column} IS NULL OR {alias}.{column}='' OR {alias}.{column}=${key})"
                    : $" AND {alias}.{column}=${key}");
            }
            if (RootId is not null)
            {
                CodexAgentActivityData.Add(command, "$root", RootId);
                clauses.Add($" AND ({alias}.public_id=$root OR {alias}.root_id=(SELECT id FROM threads WHERE public_id=$root))");
            }
            return string.Concat(clauses);
        }
    }
}
