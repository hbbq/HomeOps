using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexAnalyticsOptions
{
    internal const string Section = "Operations:CodexAnalytics";
    public bool Enabled { get; set; }
    public string DatabasePath { get; set; } = "App_Data/operations/codex-analytics.sqlite";
    public string CodexHome { get; set; } = "";
    public int BytesPerSecond { get; set; } = 1_048_576;
    public bool ObserveActivity { get; set; } = true;
    public DateTimeOffset? BackfillPriorityFromUtc { get; set; }
    public DateTimeOffset? BackfillPriorityToUtc { get; set; }
}

internal sealed record CodexAnalyticsStatus(bool Paused, string State, int FilesDiscovered, int FilesCaughtUp,
    long BytesProcessed, long BytesDiscovered, DateTimeOffset? EarliestAt, DateTimeOffset? LatestAt,
    DateTimeOffset? ObservedAt, string Coverage, string[] Reasons, long DatabaseBytes, int LastBatchBytes,
    long LastBatchMilliseconds);

internal sealed record CodexAnalyticsCoverage(string Status, string Scope, string[] Reasons);

internal sealed record CodexAnalyticsFile(string Key, string NameKey, string Path, long Size, long CreatedMs, long WrittenMs);
internal sealed record CodexAnalyticsCheckpoint(CodexHistoryCursor? Cursor, long ScannedMs, string? Reason);

internal sealed partial class CodexAnalyticsStore
{
    internal const string Scope = "localRollouts";
    private const int SchemaVersion = 4;

    private readonly string path;
    private readonly object writeGate = new();
    private volatile bool initialized;
    private BatchSample? lastBatch;

    public CodexAnalyticsStore(IOptions<CodexAnalyticsOptions> options, IHostEnvironment environment)
    {
        path = Path.GetFullPath(options.Value.DatabasePath, environment.ContentRootPath);
        var webRoot = Path.Combine(environment.ContentRootPath, "wwwroot");
        if (Under(path, webRoot) || environment is IWebHostEnvironment web && web.WebRootPath is { Length: > 0 } root && Under(path, root))
            throw new InvalidOperationException("The analytics database must be outside the web root.");
    }

    internal SqliteConnection OpenRead()
    {
        EnsureInitialized();
        return Open(SqliteOpenMode.ReadOnly);
    }

    internal void SetPaused(bool paused)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            Execute(db, null, "UPDATE import_state SET paused=$paused WHERE id=1", ("$paused", paused));
        }
    }

    internal bool IsPaused()
    {
        using var db = OpenRead();
        return Convert.ToBoolean(Scalar(db, "SELECT paused FROM import_state WHERE id=1"), CultureInfo.InvariantCulture);
    }

    internal void UpdateInventory(string home, IReadOnlyList<CodexAnalyticsFile> discovered, DateTimeOffset now,
        bool complete, string? reason)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            var homeKey = Key(home);
            if (Scalar(db, "SELECT home_key FROM import_state WHERE id=1", transaction) is string previous && previous != homeKey)
                throw new InvalidOperationException("The analytics store belongs to a different Codex home.");

            var absent = new HashSet<string>();
            using (var command = Command(db, transaction, "SELECT file_key FROM import_files WHERE present=1"))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) absent.Add(reader.GetString(0));

            foreach (var file in discovered)
            {
                absent.Remove(file.Key);
                Execute(db, transaction, """
                    INSERT INTO import_files(file_key, name_key, expected_size, created_ms, written_ms, present,
                        cursor, speed_replay, speed_cursor, activity_replay, activity_metadata_replay)
                    SELECT $key, $name, $size, $created, $written, 1, previous.cursor,
                        COALESCE(previous.speed_replay,0), previous.speed_cursor, COALESCE(previous.activity_replay,0),
                        COALESCE(previous.activity_metadata_replay,0)
                    FROM (SELECT 1) LEFT JOIN import_files previous ON previous.file_key=(
                        SELECT file_key FROM import_files WHERE name_key=$name AND cursor IS NOT NULL AND file_key<>$key
                        ORDER BY offset DESC, file_key LIMIT 1)
                    WHERE 1
                    ON CONFLICT(file_key) DO UPDATE SET expected_size=excluded.expected_size,
                        written_ms=max(excluded.created_ms,excluded.written_ms), present=1
                    WHERE expected_size<>excluded.expected_size OR written_ms<>max(excluded.created_ms,excluded.written_ms)
                        OR present=0;
                    """, ("$key", file.Key), ("$name", file.NameKey), ("$size", file.Size),
                    ("$created", file.CreatedMs), ("$written", Math.Max(file.CreatedMs, file.WrittenMs)));
            }

            // An incomplete inventory cannot disprove the presence of a previously seen file.
            if (complete)
                foreach (var key in absent)
                    Execute(db, transaction, "UPDATE import_files SET present=0 WHERE file_key=$key", ("$key", key));

            Execute(db, transaction, """
                UPDATE import_state SET home_key=$home, observed_ms=$time, inventory_complete=$complete, inventory_reason=$reason
                WHERE id=1;
                """, ("$home", homeKey), ("$time", now.ToUnixTimeMilliseconds()), ("$complete", complete), ("$reason", reason));
            transaction.Commit();
        }
    }

    internal Dictionary<string, CodexAnalyticsCheckpoint> ReadCheckpoints()
    {
        using var db = OpenRead();
        using var command = Command(db, null, """
            SELECT file_key,
                CASE WHEN speed_replay=1 OR activity_replay=1 OR activity_metadata_replay=1 THEN speed_cursor ELSE cursor END,
                scanned_ms, reason
            FROM import_files WHERE present=1
            """);
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, CodexAnalyticsCheckpoint>(StringComparer.Ordinal);
        while (reader.Read())
        {
            CodexHistoryCursor? cursor = null;
            if (!reader.IsDBNull(1))
            {
                try { cursor = JsonSerializer.Deserialize<CodexHistoryCursor>(reader.GetString(1)); }
                catch (JsonException) { }
            }
            result[reader.GetString(0)] = new(cursor, reader.GetInt64(2), OptionalString(reader, 3));
        }
        return result;
    }

    internal bool Commit(CodexAnalyticsFile file, CodexHistorySlice slice, string? project,
        DateTimeOffset now, long readMilliseconds)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            if (Convert.ToBoolean(Scalar(db, "SELECT paused FROM import_state WHERE id=1", transaction), CultureInfo.InvariantCulture))
                return false;

            string? issue = null;
            var metadata = slice.Metadata;
            if (metadata is not null)
            {
                // A prefix can disclose the origin. Let an existing project label stand until
                // the observed file has been read or two distinct project names are proven.
                var classified = slice.CaughtUp || metadata.ActivityProject == "Flera BQ-projekt"
                    ? metadata : metadata with { ActivityProject = null };
                UpsertThread(db, transaction, classified, project);
                WriteActivity(db, transaction, metadata.Id, slice.Activity, now);
                // A verified, unchanged file replayed for activity or display metadata can contain sealed token days.
                using var replayState = Command(db, transaction, """
                    SELECT (activity_replay=1 OR activity_metadata_replay=1) AND speed_replay=0 AND caught_up=1 AND
                        observed_size=expected_size AND scanned_ms>=written_ms
                    FROM import_files WHERE file_key=$key
                    """, ("$key", file.Key));
                var unchangedMetadataReplay = replayState.ExecuteScalar() is 1L;
                using var isSealed = Command(db, transaction, "SELECT 1 FROM sealed_days WHERE day=$day", ("$day", ""));
                using var insert = Command(db, transaction, """
                    INSERT INTO responses(id, thread_id, day, at_ms, model, effort, input, cached_input, output, reasoning, speed)
                    VALUES ($id,$thread,$day,$at,$model,$effort,$input,$cached,$output,$reasoning,$speed)
                    ON CONFLICT(id) DO UPDATE SET
                        model=coalesce(responses.model,excluded.model), effort=coalesce(responses.effort,excluded.effort),
                        speed=coalesce(responses.speed,excluded.speed)
                    WHERE responses.thread_id=excluded.thread_id AND responses.at_ms=excluded.at_ms AND responses.input=excluded.input
                        AND responses.cached_input=excluded.cached_input AND responses.output=excluded.output
                        AND responses.reasoning=excluded.reasoning
                        AND (responses.model IS NULL OR excluded.model IS NULL OR responses.model=excluded.model)
                        AND (responses.effort IS NULL OR excluded.effort IS NULL OR responses.effort=excluded.effort)
                        AND (responses.speed IS NULL OR excluded.speed IS NULL OR responses.speed=excluded.speed);
                    """, ("$id", Array.Empty<byte>()), ("$thread", metadata.Id), ("$day", ""), ("$at", 0L),
                    ("$model", null), ("$effort", null), ("$input", 0L), ("$cached", 0L),
                    ("$output", 0L), ("$reasoning", 0L), ("$speed", null));
                var oldest = now.UtcDateTime.Date.AddMonths(-24);
                string? currentDay = null;
                var sealedDay = false;
                foreach (var response in slice.Responses)
                {
                    if (response.At.UtcDateTime < oldest) continue;
                    if (response.At > now.AddMinutes(1))
                    {
                        issue ??= "futureResponseTime";
                        continue;
                    }
                    var day = Day(response.At);
                    if (currentDay != day)
                    {
                        isSealed.Parameters[0].Value = day;
                        sealedDay = isSealed.ExecuteScalar() is not null;
                        currentDay = day;
                    }
                    if (sealedDay)
                    {
                        if (!unchangedMetadataReplay) issue ??= "sealedDayNeedsRebuild";
                        continue;
                    }
                    insert.Parameters[0].Value = SHA256.HashData(Encoding.UTF8.GetBytes(response.ResponseId));
                    insert.Parameters[2].Value = day;
                    insert.Parameters[3].Value = response.At.ToUnixTimeMilliseconds();
                    insert.Parameters[4].Value = (object?)response.Model ?? DBNull.Value;
                    insert.Parameters[5].Value = (object?)response.Effort ?? DBNull.Value;
                    insert.Parameters[6].Value = response.Input;
                    insert.Parameters[7].Value = response.CachedInput;
                    insert.Parameters[8].Value = response.Output;
                    insert.Parameters[9].Value = response.Reasoning;
                    insert.Parameters[10].Value = (object?)response.Speed ?? DBNull.Value;
                    if (insert.ExecuteNonQuery() == 0) issue = "conflictingResponseId";
                }
            }

            // Until enrichment reads the current complete file, keep the already verified frontier.
            // A new size or newer write time independently makes a file incomplete during the replay.
            var replayDone = slice.CaughtUp || slice.Cursor.ScanOffset >= slice.TargetLength;
            var reason = slice is { HasGap: true, CaughtUp: true, Cursor: { SawLegacyUsage: true, SawUsage: false, ParseGap: false } }
                ? "legacyCountersOnly" : slice.HasGap ? "rolloutGap" : null;
            Execute(db, transaction, """
                UPDATE import_files SET
                    cursor=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $cursor ELSE cursor END,
                    speed_cursor=CASE WHEN (speed_replay=1 OR activity_replay=1 OR activity_metadata_replay=1) AND $replayDone=0
                        THEN $cursor ELSE NULL END,
                    speed_replay=CASE WHEN $replayDone=1 THEN 0 ELSE speed_replay END,
                    activity_replay=CASE WHEN $replayDone=1 THEN 0 ELSE activity_replay END,
                    activity_metadata_replay=CASE WHEN $replayDone=1 THEN 0 ELSE activity_metadata_replay END,
                    offset=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $offset ELSE offset END,
                    scan_offset=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $scanOffset ELSE scan_offset END,
                    observed_size=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $size ELSE observed_size END,
                    caught_up=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $caught ELSE caught_up END,
                    scanned_ms=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $now ELSE scanned_ms END,
                    reason=CASE WHEN (speed_replay=0 AND activity_replay=0 AND activity_metadata_replay=0) OR $replayDone=1
                        THEN $reason ELSE reason END,
                    activity_scanned_ms=CASE WHEN $activity=1 AND $replayDone=1 THEN $now ELSE activity_scanned_ms END,
                    activity_reason=CASE WHEN $activity=1 THEN $activityReason ELSE activity_reason END,
                    activity_issue=coalesce(activity_issue,CASE WHEN $reset=1 AND
                        (activity_replay=1 OR activity_scanned_ms>0 AND caught_up=0) THEN 'activitySourceReplaced' END),
                    issue=coalesce($issue,issue,CASE WHEN $reset=1 AND observed_size>=0 AND caught_up=0
                        THEN 'rolloutReplacedBeforeCatchUp' END),
                    created_ms=coalesce($created,created_ms), thread_id=coalesce($thread,thread_id)
                WHERE file_key=$key;
                """, ("$cursor", JsonSerializer.Serialize(slice.Cursor)), ("$offset", slice.Cursor.Offset),
                ("$scanOffset", slice.Cursor.ScanOffset), ("$size", slice.TargetLength), ("$caught", slice.CaughtUp),
                ("$now", now.ToUnixTimeMilliseconds()), ("$reason", reason), ("$issue", issue),
                ("$reset", slice.Reset), ("$replayDone", replayDone),
                ("$activity", slice.Activity is not null),
                ("$activityReason", slice.ActivityHasGap || metadata is null || replayDone && !slice.CaughtUp ? "activityLogGap" : null),
                ("$created", metadata?.CreatedAt?.ToUnixTimeMilliseconds()), ("$thread", metadata?.Id), ("$key", file.Key));
            transaction.Commit();
            Volatile.Write(ref lastBatch, new(slice.BytesRead, readMilliseconds));
            return true;
        }
    }

    internal void ReportInventoryUnavailable(DateTimeOffset now, string reason)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            Execute(db, null, "UPDATE import_state SET inventory_complete=0, inventory_reason=$reason, observed_ms=$time WHERE id=1",
                ("$reason", reason), ("$time", now.ToUnixTimeMilliseconds()));
        }
    }

    internal void ReportUnavailableFile(string key, DateTimeOffset now)
    {
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            Execute(db, null, "UPDATE import_files SET reason='fileUnavailable', scanned_ms=$now, caught_up=0 WHERE file_key=$key",
                ("$key", key), ("$now", now.ToUnixTimeMilliseconds()));
        }
    }

    private static void UpsertThread(SqliteConnection db, SqliteTransaction transaction, CodexHistoryMetadata metadata, string? project)
    {
        using var current = Command(db, transaction, """
            SELECT 1 FROM threads WHERE id=$id AND relation=$relation AND parent_id IS $parent
                AND project IS $project AND role IS $role AND created_ms IS $created
                AND ($activityOrigin IS NULL OR activity_origin IS $activityOrigin)
                AND ($activityProject IS NULL OR activity_project IS $activityProject OR activity_project='Flera BQ-projekt');
            """, ("$id", metadata.Id), ("$parent", metadata.ParentId), ("$project", project),
            ("$relation", metadata.Relation), ("$role", metadata.Role), ("$created", metadata.CreatedAt?.ToUnixTimeMilliseconds()),
            ("$activityOrigin", metadata.ActivityOrigin), ("$activityProject", metadata.ActivityProject));
        if (current.ExecuteScalar() is not null) return;

        Execute(db, transaction, """
            INSERT INTO threads(id,public_id,parent_id,root_id,relation,project,role,created_ms,activity_origin,activity_project)
            VALUES ($id,$public,$parent,coalesce((SELECT root_id FROM threads WHERE id=$parent), $parent, $id),
                    $relation,$project,$role,$created,$activityOrigin,$activityProject)
            ON CONFLICT(id) DO UPDATE SET
                parent_id=excluded.parent_id, root_id=excluded.root_id, relation=excluded.relation, project=excluded.project,
                role=excluded.role, created_ms=excluded.created_ms,
                activity_origin=coalesce(excluded.activity_origin,threads.activity_origin),
                activity_project=CASE WHEN threads.activity_project='Flera BQ-projekt' THEN threads.activity_project
                    ELSE coalesce(excluded.activity_project,threads.activity_project) END;
            """, ("$id", metadata.Id), ("$public", CodexMonitorProjection.PublicId(metadata.Id)), ("$parent", metadata.ParentId),
            ("$relation", metadata.Relation), ("$project", project), ("$role", metadata.Role),
            ("$created", metadata.CreatedAt?.ToUnixTimeMilliseconds()), ("$activityOrigin", metadata.ActivityOrigin),
            ("$activityProject", metadata.ActivityProject));
        // Re-parent descendants that arrived before their parent. UNION prevents cycles in malformed metadata.
        Execute(db, transaction, """
            WITH RECURSIVE descendants(id) AS (
                SELECT $id UNION SELECT t.id FROM threads AS t JOIN descendants AS d ON t.parent_id=d.id
            )
            UPDATE threads SET root_id=(SELECT root_id FROM threads WHERE id=$id)
            WHERE id IN (SELECT id FROM descendants WHERE id<>$id);
            """, ("$id", metadata.Id));
    }

    internal void RecordObservedActivity(string generation, DateTimeOffset now, string coverage,
        IReadOnlyList<CodexAnalyticsObservedState> changes)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            using var transaction = db.BeginTransaction();
            var at = now.ToUnixTimeMilliseconds();
            Execute(db, transaction, """
                INSERT INTO monitor_observations(generation,at_ms,coverage,scope) VALUES($generation,$at,$coverage,'monitorAppServer');
                """, ("$generation", generation), ("$at", at), ("$coverage", coverage));
            foreach (var state in changes)
                Execute(db, transaction, """
                    INSERT INTO monitor_activity(generation,at_ms,public_id,status,activity) VALUES($generation,$at,$id,$status,$activity);
                    """, ("$generation", generation), ("$at", at), ("$id", state.Id), ("$status", state.Status),
                    ("$activity", state.Activity));
            transaction.Commit();
        }
    }

    internal void Retain(DateTimeOffset now)
    {
        EnsureInitialized();
        lock (writeGate)
        {
            using var db = Open(SqliteOpenMode.ReadWrite);
            // Seal only days through which discovered sources have been scanned. Daily rows are immutable for routine import.
            var detailedAfter = Day(now.AddDays(-90));
            var aggregateAfter = Day(now.AddMonths(-24));
            using var transaction = db.BeginTransaction();
            Execute(db, transaction, """
                DELETE FROM responses WHERE day<$old;
                DELETE FROM daily_usage WHERE day<$old;
                DELETE FROM sealed_days WHERE day<$old;
                DELETE FROM monitor_observations WHERE at_ms<unixepoch($detail)*1000;
                DELETE FROM activity_events WHERE at_ms<unixepoch($detail)*1000;
                DELETE FROM import_files WHERE written_ms<unixepoch($old)*1000 AND present=0;
                """,
                ("$old", aggregateAfter), ("$detail", detailedAfter));
            Execute(db, transaction, """
                INSERT INTO sealed_days(day)
                SELECT DISTINCT day FROM responses
                WHERE day<$before AND coalesce((SELECT inventory_complete FROM import_state WHERE id=1),0)=1
                  AND NOT EXISTS (
                     SELECT 1 FROM import_files f WHERE f.present=1 AND
                       (f.speed_replay=1 OR f.observed_size<f.expected_size OR f.scanned_ms<f.written_ms OR f.reason='fileUnavailable'
                        OR (f.caught_up=0 AND f.scan_offset<f.expected_size))
                       AND f.created_ms < unixepoch(date(responses.day,'+1 day'))*1000
                       AND f.written_ms >= unixepoch(responses.day)*1000
                  )
                ON CONFLICT(day) DO NOTHING;
                INSERT INTO daily_usage(day,thread_id,model,effort,input,cached_input,output,reasoning,responses,speed)
                SELECT day,thread_id,coalesce(model,''),coalesce(effort,''),sum(input),sum(cached_input),sum(output),sum(reasoning),
                    count(*),coalesce(speed,'')
                FROM responses WHERE day IN (SELECT day FROM sealed_days)
                GROUP BY day,thread_id,coalesce(model,''),coalesce(effort,''),coalesce(speed,'');
                DELETE FROM responses WHERE day IN (SELECT day FROM sealed_days);
                """, ("$before", detailedAfter));
            transaction.Commit();
        }
    }

    internal CodexAnalyticsStatus GetStatus()
    {
        using var db = OpenRead();
        using var command = Command(db, null, """
            SELECT paused, observed_ms, inventory_complete, inventory_reason,
                (SELECT count(*) FROM import_files WHERE present=1),
                (SELECT count(*) FROM import_files WHERE present=1 AND observed_size>=expected_size
                    AND scan_offset>=observed_size AND scanned_ms>=written_ms),
                (SELECT coalesce(sum(min(scan_offset,expected_size)),0) FROM import_files WHERE present=1),
                (SELECT coalesce(sum(expected_size),0) FROM import_files WHERE present=1),
                (SELECT min(at_ms) FROM responses), (SELECT max(at_ms) FROM responses),
                (SELECT unixepoch(min(day))*1000 FROM daily_usage),
                (SELECT unixepoch(max(day),'+1 day')*1000-1 FROM daily_usage)
            FROM import_state WHERE id=1;
            """);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Missing analytics import state.");
        var paused = reader.GetBoolean(0);
        var observed = ReadDate(reader, 1);
        var inventoryComplete = reader.GetBoolean(2);
        var inventoryReason = OptionalString(reader, 3);
        var files = reader.GetInt32(4);
        var complete = reader.GetInt32(5);
        var processedBytes = reader.GetInt64(6);
        var discoveredBytes = reader.GetInt64(7);
        var earliest = Earlier(ReadDate(reader, 8), ReadDate(reader, 10));
        var latest = Later(ReadDate(reader, 9), ReadDate(reader, 11));
        reader.Close();

        var reasons = Reasons(db, null, null).ToList();
        if (inventoryReason is not null) reasons.Add(inventoryReason);
        if (!inventoryComplete && inventoryReason is null) reasons.Add("inventoryPending");
        var state = inventoryReason is not null && files == 0 ? "unavailable"
            : observed is null ? "scanning" : complete < files && reasons.Contains("importPending") ? "importing" : "caughtUp";
        var sample = Volatile.Read(ref lastBatch);
        return new(paused, state, files, complete, processedBytes, discoveredBytes, earliest, latest, observed,
            earliest is null ? "unknown" : reasons.Count == 0 ? "complete" : "partial", reasons.Distinct().ToArray(),
            DatabaseBytes(), sample?.Bytes ?? 0, sample?.Milliseconds ?? 0);
    }

    internal CodexAnalyticsCoverage GetCoverage(SqliteConnection db, DateTimeOffset from, DateTimeOffset to,
        SqliteTransaction? transaction = null)
    {
        using var command = Command(db, transaction, """
            SELECT observed_ms,inventory_complete,inventory_reason,
                (SELECT min(created_ms) FROM import_files),
                EXISTS (SELECT 1 FROM responses WHERE at_ms >= $from AND at_ms < $to) OR
                EXISTS (SELECT 1 FROM daily_usage WHERE day >= $firstDay AND day <= $lastDay)
            FROM import_state WHERE id=1;
            """, ("$from", from.ToUnixTimeMilliseconds()), ("$to", to.ToUnixTimeMilliseconds()),
            ("$firstDay", Day(from)), ("$lastDay", Day(to.AddTicks(-1))));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return new("unknown", Scope, ["inventoryPending"]);
        var observed = ReadDate(reader, 0);
        var inventoryComplete = reader.GetBoolean(1);
        var inventoryReason = OptionalString(reader, 2);
        var started = ReadDate(reader, 3);
        var available = reader.GetBoolean(4);
        reader.Close();

        var reasons = Reasons(db, from, to, transaction).ToList();
        if (!inventoryComplete) reasons.Add(inventoryReason ?? "inventoryPending");
        if (started is null || from < started) reasons.Add("beforeAvailableHistory");
        if (observed is null || to > observed) reasons.Add("afterLastObservation");
        if (observed is { } known && from.UtcDateTime.Date < known.UtcDateTime.Date.AddMonths(-24)) reasons.Add("beforeRetention");
        var status = reasons.Count == 0 ? "complete" : available ? "partial" : "unknown";
        return new(status, Scope, reasons.Distinct().ToArray());
    }

    private static string[] Reasons(SqliteConnection db, DateTimeOffset? from, DateTimeOffset? to, SqliteTransaction? transaction = null)
    {
        using var command = Command(db, transaction, """
            WITH relevant AS (
                SELECT name_key,present,reason,issue,observed_size,expected_size,scanned_ms,written_ms,caught_up,scan_offset
                FROM import_files f
                WHERE ($from IS NULL OR written_ms >= $from) AND ($to IS NULL OR created_ms < $to)
            )
            SELECT DISTINCT reason FROM relevant WHERE present=1 AND reason IS NOT NULL
            UNION SELECT DISTINCT issue FROM relevant WHERE issue IS NOT NULL
            UNION SELECT 'importPending' FROM relevant WHERE present=1 AND
                (observed_size<expected_size OR scanned_ms<written_ms OR reason='fileUnavailable'
                 OR (caught_up=0 AND scan_offset<expected_size))
            UNION SELECT 'missingRollout' FROM relevant f WHERE present=0 AND (caught_up=0 OR reason IS NOT NULL)
                AND NOT EXISTS (SELECT 1 FROM import_files reused WHERE reused.name_key=f.name_key
                  AND reused.present=1 AND reused.caught_up=1 AND reused.reason IS NULL)
            ORDER BY 1;
            """, ("$from", from?.ToUnixTimeMilliseconds()), ("$to", to?.ToUnixTimeMilliseconds()));
        using var reader = command.ExecuteReader();
        var reasons = new List<string>();
        while (reader.Read()) reasons.Add(reader.GetString(0));
        return reasons.ToArray();
    }

    internal static string Key(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? value.ToUpperInvariant() : value)));

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) => a is null || b < a ? b : a;
    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;
    private static DateTimeOffset? ReadDate(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(index));
    private static string? OptionalString(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private long DatabaseBytes()
    {
        try
        {
            var database = new FileInfo(path);
            var wal = new FileInfo(path + "-wal");
            return database.Length + (wal.Exists ? wal.Length : 0);
        }
        catch (IOException) { return 0; }
    }

    private static bool Under(string candidate, string directory)
    {
        var relative = Path.GetRelativePath(directory, candidate);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void EnsureInitialized()
    {
        if (initialized) return;
        lock (writeGate)
        {
            if (initialized) return;
            var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
            var ancestor = directory;
            while (!ancestor.Exists && ancestor.Parent is { } parent) ancestor = parent;
            if (!CodexLocalPath.IsDirectory(ancestor.FullName))
                throw new UnauthorizedAccessException("The analytics database location is unavailable.");
            Directory.CreateDirectory(directory.FullName);
            if (!CodexLocalPath.IsDirectory(directory.FullName) ||
                File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("The analytics database location is unavailable.");
            SQLitePCL.Batteries_V2.Init();
            using var db = Open(SqliteOpenMode.ReadWriteCreate);
            var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version"), CultureInfo.InvariantCulture);
            if (version is < 0 or > SchemaVersion) throw new InvalidOperationException("Unsupported analytics database version.");
            Execute(db, null, "PRAGMA journal_mode=WAL; PRAGMA journal_size_limit=8388608;");
            if (version < SchemaVersion)
            {
                using var transaction = db.BeginTransaction();
                // Recheck after securing the SQLite writer lock if another instance initialized first.
                version = Convert.ToInt32(Scalar(db, "PRAGMA user_version", transaction), CultureInfo.InvariantCulture);
                if (version == 0) Execute(db, transaction, Schema);
                if (version < 2)
                {
                    Execute(db, transaction, UpgradeTo2);
                    Execute(db, transaction, "PRAGMA user_version=2;");
                }
                if (version < 3)
                {
                    Execute(db, transaction, UpgradeTo3);
                    Execute(db, transaction, "PRAGMA user_version=3;");
                }
                if (version < 4)
                {
                    Execute(db, transaction, UpgradeTo4);
                    Execute(db, transaction, "PRAGMA user_version=4;");
                }
                transaction.Commit();
            }
            initialized = true;
        }
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            DefaultTimeout = 2,
            ForeignKeys = true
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
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(db, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? transaction = null)
    {
        using var command = Command(db, transaction, sql);
        return command.ExecuteScalar();
    }

    private sealed record BatchSample(int Bytes, long Milliseconds);

    private const string Schema = """
        CREATE TABLE import_state(
            id INTEGER PRIMARY KEY CHECK(id=1), paused INTEGER NOT NULL DEFAULT 0, home_key TEXT, observed_ms INTEGER,
            inventory_complete INTEGER NOT NULL DEFAULT 0, inventory_reason TEXT
        );
        INSERT INTO import_state(id) VALUES(1);
        CREATE TABLE import_files(
            file_key TEXT PRIMARY KEY, name_key TEXT NOT NULL, expected_size INTEGER NOT NULL, created_ms INTEGER NOT NULL,
            written_ms INTEGER NOT NULL, present INTEGER NOT NULL, cursor TEXT, thread_id TEXT,
            offset INTEGER NOT NULL DEFAULT 0, scan_offset INTEGER NOT NULL DEFAULT 0, observed_size INTEGER NOT NULL DEFAULT -1,
            scanned_ms INTEGER NOT NULL DEFAULT 0, caught_up INTEGER NOT NULL DEFAULT 0, reason TEXT, issue TEXT
        );
        CREATE INDEX import_file_names ON import_files(name_key,present);
        CREATE TABLE threads(
            id TEXT PRIMARY KEY COLLATE NOCASE, public_id TEXT NOT NULL UNIQUE,
            parent_id TEXT COLLATE NOCASE, root_id TEXT NOT NULL COLLATE NOCASE, relation TEXT NOT NULL,
            project TEXT, role TEXT, created_ms INTEGER
        );
        CREATE INDEX thread_parent ON threads(parent_id);
        CREATE INDEX thread_root ON threads(root_id,id);
        CREATE INDEX thread_project ON threads(project,id);
        CREATE TABLE responses(
            id BLOB PRIMARY KEY, thread_id TEXT NOT NULL REFERENCES threads(id), day TEXT NOT NULL, at_ms INTEGER NOT NULL,
            model TEXT, effort TEXT, input INTEGER NOT NULL, cached_input INTEGER NOT NULL, output INTEGER NOT NULL,
            reasoning INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX response_time ON responses(at_ms);
        CREATE INDEX response_thread_time ON responses(thread_id COLLATE NOCASE,at_ms);
        CREATE INDEX response_day ON responses(day);
        CREATE TABLE daily_usage(
            day TEXT NOT NULL, thread_id TEXT NOT NULL REFERENCES threads(id), model TEXT NOT NULL, effort TEXT NOT NULL,
            input INTEGER NOT NULL, cached_input INTEGER NOT NULL, output INTEGER NOT NULL, reasoning INTEGER NOT NULL,
            responses INTEGER NOT NULL, PRIMARY KEY(day,thread_id,model,effort)
        ) WITHOUT ROWID;
        CREATE INDEX daily_thread ON daily_usage(thread_id COLLATE NOCASE,day);
        CREATE TABLE sealed_days(day TEXT PRIMARY KEY) WITHOUT ROWID;
        CREATE TABLE analysis_markers(
            id INTEGER PRIMARY KEY, at_ms INTEGER NOT NULL, kind TEXT NOT NULL,
            thread_id TEXT REFERENCES threads(id), value_json TEXT NOT NULL CHECK(json_valid(value_json))
        );
        CREATE INDEX analysis_marker_time ON analysis_markers(at_ms);
        CREATE TABLE monitor_observations(
            generation TEXT NOT NULL, at_ms INTEGER NOT NULL, coverage TEXT NOT NULL, scope TEXT NOT NULL,
            PRIMARY KEY(generation,at_ms)
        ) WITHOUT ROWID;
        CREATE INDEX monitor_observation_time ON monitor_observations(at_ms);
        CREATE TABLE monitor_activity(
            generation TEXT NOT NULL, at_ms INTEGER NOT NULL, public_id TEXT NOT NULL, status TEXT NOT NULL, activity TEXT,
            PRIMARY KEY(generation,at_ms,public_id),
            FOREIGN KEY(generation,at_ms) REFERENCES monitor_observations(generation,at_ms) ON DELETE CASCADE
        ) WITHOUT ROWID;
        CREATE INDEX monitor_thread_time ON monitor_activity(public_id,at_ms);
        CREATE VIEW usage_rows AS
            SELECT day,at_ms,thread_id,model,effort,input,cached_input,output,reasoning,1 AS responses
            FROM responses
            UNION ALL
            SELECT day,NULL,thread_id,nullif(model,''),nullif(effort,''),input,cached_input,output,reasoning,responses
            FROM daily_usage;
        """;

    private const string UpgradeTo2 = """
        ALTER TABLE responses ADD COLUMN speed TEXT
            CHECK(speed IN ('standard','fast','ultrafast','flex','unsupported'));
        DROP VIEW usage_rows;
        DROP INDEX daily_thread;
        ALTER TABLE daily_usage RENAME TO daily_usage_v1;
        CREATE TABLE daily_usage(
            day TEXT NOT NULL, thread_id TEXT NOT NULL REFERENCES threads(id), model TEXT NOT NULL, effort TEXT NOT NULL,
            input INTEGER NOT NULL, cached_input INTEGER NOT NULL, output INTEGER NOT NULL, reasoning INTEGER NOT NULL,
            responses INTEGER NOT NULL, speed TEXT NOT NULL DEFAULT ''
                CHECK(speed IN ('','standard','fast','ultrafast','flex','unsupported')),
            PRIMARY KEY(day,thread_id,model,effort,speed)
        ) WITHOUT ROWID;
        INSERT INTO daily_usage(day,thread_id,model,effort,input,cached_input,output,reasoning,responses)
        SELECT day,thread_id,model,effort,input,cached_input,output,reasoning,responses FROM daily_usage_v1;
        DROP TABLE daily_usage_v1;
        CREATE INDEX daily_thread ON daily_usage(thread_id COLLATE NOCASE,day);
        CREATE VIEW usage_rows AS
            SELECT day,at_ms,thread_id,model,effort,input,cached_input,output,reasoning,1 AS responses,speed
            FROM responses
            UNION ALL
            SELECT day,NULL,thread_id,nullif(model,''),nullif(effort,''),input,cached_input,output,reasoning,responses,nullif(speed,'')
            FROM daily_usage;

        -- Reuse the normal idempotent importer to enrich available detailed records.
        -- Leave older checkpoints intact to avoid reimporting sealed UTC days.
        ALTER TABLE import_files ADD COLUMN speed_replay INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE import_files ADD COLUMN speed_cursor TEXT;
        UPDATE import_files SET speed_replay=1
        WHERE present=1 AND cursor IS NOT NULL AND created_ms >= unixepoch('now','start of day','-90 days') * 1000;
        """;

    private const string UpgradeTo4 = """
        ALTER TABLE threads ADD COLUMN activity_origin TEXT;
        ALTER TABLE threads ADD COLUMN activity_project TEXT;
        ALTER TABLE import_files ADD COLUMN activity_metadata_replay INTEGER NOT NULL DEFAULT 0;
        CREATE INDEX IF NOT EXISTS response_activity_hour
            ON responses((at_ms / 3600000),thread_id,model,effort,at_ms,input,output,cached_input,reasoning);
        -- Keep the verified token frontier. Replay only rollouts that may contribute to the current
        -- Stockholm display horizon and reuse the same bounded enrichment cursor.
        UPDATE import_files SET activity_metadata_replay=1, speed_cursor=NULL
        WHERE (cursor IS NOT NULL OR speed_replay=1 OR activity_replay=1)
            AND written_ms>=unixepoch('now','start of day','-15 days')*1000;
        """;
}
