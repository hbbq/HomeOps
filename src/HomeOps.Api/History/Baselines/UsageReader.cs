using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.History.Baselines;

internal static class UsageReader
{
    private const int EntryLimit = 250_000;
    private const int GapLimit = 40_000;
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);

    internal static UsageSnapshot Load(CodexAnalyticsStore store, DateTimeOffset asOf, DateTimeOffset now,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var db = store.OpenUsageRead();
            if (db is null)
                return Unavailable("usageStoreUnavailable");

            using var transaction = db.BeginTransaction(deferred: true);
            using var state = Command(transaction, """
                SELECT observed_ms, inventory_complete, inventory_reason, (SELECT min(created_ms) FROM import_files)
                FROM import_state WHERE id=1
                """);
            using var status = state.ExecuteReader();
            if (!status.Read() || status.IsDBNull(0))
                return Unavailable("inventoryPending");
            var observed = DateTimeOffset.FromUnixTimeMilliseconds(status.GetInt64(0));
            var cutoff = Min(asOf, Min(observed, now));
            var watermark = Min(observed, now);
            var retention = new DateTimeOffset(now.UtcDateTime.Date.AddMonths(-24), TimeSpan.Zero);
            var earliest = status.IsDBNull(3) ? (DateTimeOffset?)null
                : Max(retention, DateTimeOffset.FromUnixTimeMilliseconds(status.GetInt64(3)));
            var inventoryIssue = status.GetBoolean(1) ? null
                : status.IsDBNull(2) ? "inventoryPending" : status.GetString(2);
            status.Close();

            var stale = Min(asOf, now) - watermark > Freshness;
            var requestedStart = asOf.ToUniversalTime().AddTicks(-Math.Min(asOf.UtcTicks, TimeSpan.FromDays(85).Ticks));
            var lower = Max(requestedStart, retention);
            if (cutoff <= lower)
                return Unavailable(stale ? "stale" : inventoryIssue ?? "prehistory", earliest, watermark);
            using var sha = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            using var digest = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            digest.Write("verified-local-rollouts-v1");
            digest.Write(cutoff.UtcTicks);
            digest.Write(lower.UtcTicks);
            digest.Write(earliest is { } known && known < cutoff ? known.UtcTicks : -1);
            digest.Write(inventoryIssue ?? "");

            var gaps = ReadGaps(transaction, lower, cutoff, digest, ct);
            if (gaps.Count > GapLimit)
                return Unavailable("usageReadLimit", earliest, watermark);
            var sealedDays = new List<DateTimeOffset>();
            using (var command = Command(transaction, """
                SELECT day FROM sealed_days WHERE day >= $from AND day <= $to ORDER BY day
                """, ("$from", Day(lower)), ("$to", Day(cutoff.AddTicks(-1)))))
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                {
                    var day = rows.GetString(0);
                    sealedDays.Add(DateTimeOffset.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal));
                    digest.Write("sealed");
                    digest.Write(day);
                }

            var entries = ReadEntries(transaction, lower, cutoff, digest, ct);
            if (entries.Count > EntryLimit)
                return Unavailable("usageReadLimit", earliest, watermark);
            digest.Flush();
            stream.FlushFinalBlock();
            var mixed = gaps.Any(gap => gap.Reason == "mixedLegacyRollout");
            var reasons = new List<string>();
            if (inventoryIssue is not null) reasons.Add(inventoryIssue);
            if (stale) reasons.Add("stale");
            if (mixed) reasons.Add("mixedLegacyRollout");
            return new(earliest, watermark, Convert.ToHexString(sha.Hash!), reasons.ToArray(), Read);

            UsageWindow Read(DateTimeOffset start, DateTimeOffset end)
            {
                ct.ThrowIfCancellationRequested();
                if (stale) return new(0, 0, "stale");
                if (inventoryIssue is not null) return new(0, 0, inventoryIssue);
                if (start >= end) return new(0, 0, "emptyWindow");
                if (earliest is null || start < earliest) return new(0, 0, "prehistory");
                if (start < lower) return new(0, 0, "outsideUsageHorizon");
                if (end > cutoff) return new(0, 0, "afterLastObservation");

                var from = CeilingMilliseconds(start);
                var to = CeilingMilliseconds(end);
                foreach (var gap in gaps)
                    if (gap.Start < to && gap.End >= from && gap.Reason != "mixedLegacyRollout")
                        return new(0, 0, gap.Reason);

                if (sealedDays.Any(day => day < end && day.AddDays(1) > start &&
                    (start > day || end < day.AddDays(1))))
                    return new(0, 0, "archiveDayBoundary");

                var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long tokens = 0;
                for (var index = LowerBound(entries, from); index < entries.Count && entries[index].At < to; index++)
                {
                    var entry = entries[index];
                    if (entry.Input < 0 || entry.Output < 0 || entry.Input > long.MaxValue - tokens ||
                        entry.Output > long.MaxValue - tokens - entry.Input)
                        return new(0, 0, "invalidUsageRecord");
                    tokens += entry.Input + entry.Output;
                    sessions.Add(entry.Thread);
                }
                return new(tokens, sessions.Count);
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or FormatException)
        {
            ct.ThrowIfCancellationRequested();
            return Unavailable("usageStoreUnavailable");
        }
    }

    private static List<Gap> ReadGaps(SqliteTransaction transaction, DateTimeOffset lower, DateTimeOffset cutoff,
        BinaryWriter digest, CancellationToken ct)
    {
        // The analytics coverage checks use rollout lifetime to select relevant files. Copy their
        // overlapping issues into the snapshot so every subsequent window shares the same database revision.
        using var command = Command(transaction, """
            WITH relevant AS MATERIALIZED (
                SELECT * FROM import_files WHERE written_ms >= $from AND created_ms < $to
            ), gaps AS (
                SELECT created_ms, written_ms, reason FROM relevant WHERE present=1 AND reason IS NOT NULL
                UNION
                SELECT created_ms, written_ms, issue FROM relevant WHERE issue IS NOT NULL
                UNION
                SELECT created_ms, written_ms, 'importPending' FROM relevant WHERE present=1 AND
                    (observed_size<expected_size OR scanned_ms<written_ms OR reason='fileUnavailable'
                     OR (caught_up=0 AND scan_offset<expected_size))
                UNION
                SELECT created_ms, written_ms, 'missingRollout' FROM relevant f WHERE present=0
                    AND (caught_up=0 OR reason IS NOT NULL) AND NOT EXISTS (
                        SELECT 1 FROM import_files reused WHERE reused.name_key=f.name_key
                        AND reused.present=1 AND reused.caught_up=1 AND reused.reason IS NULL)
                UNION
                SELECT created_ms, written_ms, 'mixedLegacyRollout' FROM relevant
                    WHERE CASE WHEN json_valid(cursor) THEN
                        json_extract(cursor, '$.SawLegacyUsage') AND json_extract(cursor, '$.SawUsage') END
            )
            SELECT created_ms, written_ms, reason FROM gaps ORDER BY created_ms, written_ms, reason LIMIT $limit
            """, ("$from", CeilingMilliseconds(lower)), ("$to", CeilingMilliseconds(cutoff)), ("$limit", GapLimit + 1));
        using var rows = command.ExecuteReader();
        var result = new List<Gap>();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            var gap = new Gap(rows.GetInt64(0), Math.Min(rows.GetInt64(1), CeilingMilliseconds(cutoff)), rows.GetString(2));
            result.Add(gap);
            digest.Write("gap");
            digest.Write(gap.Start);
            digest.Write(gap.End);
            digest.Write(gap.Reason);
        }
        return result;
    }

    private static List<Entry> ReadEntries(SqliteTransaction transaction, DateTimeOffset lower, DateTimeOffset cutoff,
        BinaryWriter digest, CancellationToken ct)
    {
        using var precise = Command(transaction, """
            SELECT at_ms, thread_id, input, output, id FROM responses
            WHERE at_ms >= $from AND at_ms < $to ORDER BY at_ms, id LIMIT $limit
            """, ("$from", CeilingMilliseconds(lower)), ("$to", CeilingMilliseconds(cutoff)), ("$limit", EntryLimit + 1));
        var entries = new List<Entry>();
        Append(precise, "response");
        if (entries.Count > EntryLimit)
            return entries;

        using var archived = Command(transaction, """
            SELECT unixepoch(day)*1000, thread_id, input, output, responses FROM daily_usage
            WHERE day >= $from AND day < $to ORDER BY day, thread_id, model, effort, speed LIMIT $limit
            """, ("$from", Day(lower.UtcDateTime.TimeOfDay == TimeSpan.Zero ? lower : lower.AddDays(1))),
            ("$to", Day(cutoff)), ("$limit", EntryLimit + 1 - entries.Count));
        Append(archived, "daily");
        entries.Sort(static (left, right) => left.At.CompareTo(right.At));
        return entries;

        void Append(SqliteCommand command, string kind)
        {
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                var entry = new Entry(rows.GetInt64(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3));
                entries.Add(entry);
                digest.Write(kind);
                digest.Write(entry.At);
                digest.Write(entry.Thread);
                digest.Write(entry.Input);
                digest.Write(entry.Output);
                if (kind == "response")
                    digest.Write((byte[])rows.GetValue(4));
                else
                    digest.Write(rows.GetInt64(4));
            }
        }
    }

    private static int LowerBound(List<Entry> entries, long at)
    {
        var first = 0;
        var last = entries.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (entries[middle].At < at) first = middle + 1;
            else last = middle;
        }
        return first;
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static UsageSnapshot Unavailable(string reason, DateTimeOffset? earliest = null,
        DateTimeOffset? watermark = null) => new(earliest, watermark, reason, [reason], (_, _) => new(0, 0, reason));

    private static long CeilingMilliseconds(DateTimeOffset value) =>
        value.ToUnixTimeMilliseconds() + (value.UtcTicks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);

    private static string Day(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
    private readonly record struct Gap(long Start, long End, string Reason);
    private readonly record struct Entry(long At, string Thread, long Input, long Output);
}
