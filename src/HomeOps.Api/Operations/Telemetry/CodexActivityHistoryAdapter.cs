using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations;

internal sealed class CodexActivityHistoryAdapter(CodexAnalyticsStore store)
{
    private static readonly TimeSpan InventoryTolerance = TimeSpan.FromSeconds(30);
    private const long MillisecondsPerHour = 60 * 60 * 1000;

    internal CodexActivityData Read(DateTimeOffset now, CodexActivityAccount? account, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var connection = store.OpenRead();
        using var snapshot = connection.BeginTransaction(deferred: true);
        var today = CodexActivityProjection.LocalDate(now);
        var first = CodexActivityProjection.HistoryStart(now);
        var from = StartOfDay(first);
        var observed = ReadObservation(connection, snapshot);

        // The inventory is sampled every 15 seconds. A current day has no verified
        // coverage beyond the latest inventory, even when it is a fresh sample.
        var confirmedThrough = observed is { } known && known < now && known >= now - InventoryTolerance &&
            known >= StartOfDay(today) ? known : now;
        var rows = ReadRollouts(connection, snapshot, from, confirmedThrough, token);
        var complete = new HashSet<DateOnly>();
        var reasons = new HashSet<string>(StringComparer.Ordinal);
        for (var date = first; date <= today; date = date.AddDays(1))
        {
            token.ThrowIfCancellationRequested();
            var start = StartOfDay(date);
            var end = date == today ? confirmedThrough : StartOfDay(date.AddDays(1));
            if (start >= end)
            {
                reasons.Add("afterLastObservation");
                continue;
            }

            var coverage = store.GetCoverage(connection, start, end, snapshot);
            if (coverage.Status == "complete") complete.Add(date);
            else reasons.UnionWith(coverage.Reasons);
        }

        var todayComplete = complete.Contains(today);
        var weekComplete = Enumerable.Range(0, 7).All(index => complete.Contains(today.AddDays(-index)));
        var knownHours = KnownHours(connection, snapshot, today, confirmedThrough, todayComplete, token);
        var data = CodexActivityProjection.Build(rows.Values, now, weekComplete, account,
            historyComplete: complete.Count == CodexActivityProjection.HistoryDays);
        return data with
        {
            UsesSharedHistory = true,
            ObservedThrough = observed > now ? now : observed,
            CoverageReasons = reasons.Order(StringComparer.Ordinal).ToArray(),
            TodaySessions = Known(data.TodaySessions, todayComplete),
            TodayMainSessions = Known(data.TodayMainSessions, todayComplete),
            SevenDaySessions = Known(data.SevenDaySessions, weekComplete),
            TodayTokens = Known(data.TodayTokens, todayComplete),
            SevenDayTokens = Known(data.SevenDayTokens, weekComplete),
            TodayBreakdown = Known(data.TodayTokens, todayComplete) is null ? null : data.TodayBreakdown,
            SevenDayBreakdown = Known(data.SevenDayTokens, weekComplete) is null ? null : data.SevenDayBreakdown,
            Projects = KnownDimensions(data.Projects, weekComplete),
            Models = KnownDimensions(data.Models, weekComplete),
            Reasoning = KnownDimensions(data.Reasoning, weekComplete),
            Origins = KnownDimensions(data.Origins, weekComplete),
            Days = data.Days.Where(row => complete.Contains(row.Date) || row.Tokens > 0).ToArray(),
            Hours = data.Hours.Where(row => row.Tokens > 0 || knownHours.Contains(row.Hour)).ToArray(),
            ComparisonDays = data.ComparisonDays.Select(day => complete.Contains(day.Date) ? day : day with
            {
                Breakdown = day.Breakdown is { TotalTokens: > 0 } ? day.Breakdown : null,
                Projects = KnownDimensions(day.Projects, complete: false),
                Partial = true
            }).ToArray()
        };
    }

    private static Dictionary<string, CodexActivityRolloutState> ReadRollouts(SqliteConnection connection,
        SqliteTransaction snapshot, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        var result = new Dictionary<string, CodexActivityRolloutState>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        var first = from.ToUnixTimeMilliseconds();
        var until = to.ToUnixTimeMilliseconds();
        command.Parameters.AddWithValue("$from", first);
        command.Parameters.AddWithValue("$until", until);
        // The covering hour index orders these groups without fetching response rows by their
        // hash IDs or building a temporary sort. Exact millisecond bounds still decide membership.
        command.Parameters.AddWithValue("$firstHour", first / MillisecondsPerHour);
        command.Parameters.AddWithValue("$lastHour", (until - 1) / MillisecondsPerHour);
        command.CommandText = $"""
            WITH response_hours AS (
                SELECT thread_id, at_ms/{MillisecondsPerHour} AS utc_hour, model, effort,
                    sum(input) AS input, sum(output) AS output, sum(cached_input) AS cached, sum(reasoning) AS reasoning
                FROM responses
                WHERE at_ms/{MillisecondsPerHour} BETWEEN $firstHour AND $lastHour
                  AND at_ms >= $from AND at_ms < $until
                GROUP BY utc_hour, thread_id, model, effort
            )
            SELECT t.id, t.created_ms, t.activity_project, t.project, t.activity_origin, t.relation,
                h.utc_hour, h.model, h.effort, h.input, h.output, h.cached, h.reasoning
            FROM response_hours h JOIN threads t ON t.id=h.thread_id
            UNION ALL
            SELECT t.id, t.created_ms, t.activity_project, t.project, t.activity_origin, t.relation,
                NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM threads t
            WHERE t.created_ms >= $from AND t.created_ms < $until
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var id = reader.GetString(0);
            if (!result.TryGetValue(id, out var row))
            {
                row = new CodexActivityRolloutState
                {
                    SessionHash = id,
                    CreatedAt = reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                    InitialLocation = OptionalText(reader, 2) ?? OptionalText(reader, 3) ?? "Okänt projekt",
                    Origin = OptionalText(reader, 4) ?? (OptionalText(reader, 5) == "subagent" ? "Subagent" : "Okänd")
                };
                result.Add(id, row);
            }
            if (reader.IsDBNull(6)) continue;
            var hour = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6) * MillisecondsPerHour);
            var local = TimeZoneInfo.ConvertTime(hour, CodexActivityProjection.Stockholm);
            row.Buckets.Add(new(DateOnly.FromDateTime(local.DateTime), local.Hour,
                CodexActivityProjection.DisplayModel(OptionalText(reader, 7)), CodexActivityProjection.DisplayEffort(OptionalText(reader, 8)),
                new(reader.GetInt64(9), reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12))));
        }
        return result;
    }

    private static DateTimeOffset? ReadObservation(SqliteConnection connection, SqliteTransaction snapshot)
    {
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "SELECT observed_ms FROM import_state WHERE id=1";
        return command.ExecuteScalar() is long milliseconds ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
    }

    private HashSet<int> KnownHours(SqliteConnection connection, SqliteTransaction snapshot, DateOnly today,
        DateTimeOffset through, bool todayComplete, CancellationToken token)
    {
        var complete = new HashSet<int>();
        var incomplete = new HashSet<int>();
        for (var start = StartOfDay(today); start < through; start = start.AddHours(1))
        {
            token.ThrowIfCancellationRequested();
            var hour = TimeZoneInfo.ConvertTime(start, CodexActivityProjection.Stockholm).Hour;
            var end = start.AddHours(1);
            if (end > through) end = through;
            var confirmed = todayComplete || store.GetCoverage(connection, start, end, snapshot).Status == "complete";
            (confirmed ? complete : incomplete).Add(hour);
        }
        // A repeated Stockholm hour is one chart bucket. Any uncovered occurrence makes
        // its zero unknown, while its verified responses still contribute a subtotal.
        complete.ExceptWith(incomplete);
        return complete;
    }

    private static DateTimeOffset StartOfDay(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), CodexActivityProjection.Stockholm);

    private static string? OptionalText(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    private static int? Known(int? value, bool complete) => complete || value > 0 ? value : null;
    private static long? Known(long? value, bool complete) => complete || value > 0 ? value : null;
    private static CodexActivityDimension[] KnownDimensions(CodexActivityDimension[] dimensions, bool complete) =>
        complete ? dimensions : dimensions.Where(row => row.Tokens > 0).ToArray();
}
