using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexAnalyticsTotals(long Input, long CachedInput, long Output, long Reasoning, long Responses,
    decimal? EstimatedCredits = null, long RatedResponses = 0, long AssumedSpeedResponses = 0)
{
    public long Total => Input + Output;
    public long UncachedInput => Input - CachedInput;
}

internal sealed record CodexAnalyticsPoint(string Key, CodexAnalyticsTotals Totals);
internal sealed record CodexAnalyticsSession(string Id, string? ParentId, string RootId, string Relation, string Project,
    string Role, DateTimeOffset? CreatedAt, DateTimeOffset? LastResponseAt, CodexAnalyticsTotals Totals);
internal sealed record CodexAnalyticsRange(DateTimeOffset From, DateTimeOffset To);
internal sealed record CodexAnalyticsUsage(CodexAnalyticsRange Range, string Bucket, CodexAnalyticsCoverage Coverage,
    CodexAnalyticsTotals Totals, List<CodexAnalyticsPoint> Series, Dictionary<string, List<CodexAnalyticsPoint>> Groups);
internal sealed record CodexAnalyticsSelection(CodexAnalyticsRange Range, CodexAnalyticsRange? Compare,
    string Bucket, string Metric, IReadOnlyDictionary<string, string> Filters, IReadOnlyList<string>? GroupBy = null);

internal static class CodexAnalyticsQueries
{
    internal static readonly string[] Dimensions = ["project", "root", "session", "relation", "model", "effort", "role", "speed"];
    private static readonly string[] DistributionDimensions = ["project", "relation", "model", "effort", "role", "speed"];
    private const string TotalsSql =
        """
        COALESCE(SUM(input),0), COALESCE(SUM(cached_input),0), COALESCE(SUM(output),0),
        COALESCE(SUM(reasoning),0), COALESCE(SUM(responses),0), SUM(estimated_credits),
        COALESCE(SUM(CASE WHEN estimated_credits IS NOT NULL THEN responses END),0),
        COALESCE(SUM(CASE WHEN estimated_credits IS NOT NULL AND speed='unknown' THEN responses END),0)
        """;
    private const string CreditExpression = CodexCreditRateCard.SqlFunction + "(u.model,u.speed,{0},u.day,u.input,u.cached_input,u.output)";
    private const int MaxGroupRows = 40;
    private const int MaxBuckets = 370;

    internal static bool IsPublicId(string? value) => value is { Length: 24 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool TrySelection(IQueryCollection query, DateTimeOffset now, out CodexAnalyticsSelection selection)
    {
        selection = null!;
        if (!TryRange(query["from"], query["to"], out var range) ||
            range.To > now.AddDays(1) || range.From < now.AddMonths(-25))
            return false;

        CodexAnalyticsRange? compare = null;
        if (query.ContainsKey("compareFrom") || query.ContainsKey("compareTo"))
        {
            if (!TryRange(query["compareFrom"], query["compareTo"], out var other) ||
                other.To > now.AddDays(1) || other.From < now.AddMonths(-25))
                return false;
            compare = other;
        }

        var bucket = query["bucket"].ToString();
        if (bucket.Length == 0) bucket = "auto";
        if (bucket is not ("auto" or "hour" or "day" or "week" or "month")) return false;
        var metric = query["metric"].ToString();
        if (metric.Length == 0) metric = "total";
        if (metric is not ("total" or "input" or "uncachedInput" or "cachedInput" or "output" or "reasoning" or "responses"
            or CodexCreditRateCard.Metric))
            return false;

        var filters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dimension in Dimensions)
        {
            if (!query.TryGetValue(dimension, out var value)) continue;
            var filter = value.ToString();
            if (value.Count != 1 || filter.Length is < 1 or > 160 || filter.Any(char.IsControl) ||
                ((dimension is "root" or "session") && !IsPublicId(filter)) ||
                (dimension == "speed" && filter is not ("standard" or "fast" or "ultrafast" or "flex" or "unsupported" or "unknown")))
                return false;
            filters.Add(dimension, filter);
        }
        string[]? groupBy = null;
        if (query.TryGetValue("groupBy", out var requestedGroups))
        {
            if (requestedGroups.Count != 1 || requestedGroups.ToString().Length > 80) return false;
            groupBy = requestedGroups.ToString().Split(',');
            if (groupBy.Any(group => !Dimensions.Contains(group, StringComparer.Ordinal)) ||
                groupBy.Distinct(StringComparer.Ordinal).Count() != groupBy.Length)
                return false;
        }
        selection = new(range, compare, bucket, metric, filters, groupBy);
        return true;
    }

    private static bool TryRange(string? from, string? to, out CodexAnalyticsRange range)
    {
        range = null!;
        if (!TryTime(from, out var start) || !TryTime(to, out var end) || start >= end ||
            end - start > TimeSpan.FromDays(732)) return false;
        range = new(start, end);
        return true;
    }

    private static bool TryTime(string? value, out DateTimeOffset time)
    {
        time = default;
        return value is { Length: >= 20 and <= 35 } && value[10] == 'T' && value.EndsWith('Z') &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time) &&
            time.Ticks % TimeSpan.TicksPerMillisecond == 0;
    }

    internal static string EffectiveBucket(CodexAnalyticsSelection selection, DateTimeOffset now)
    {
        var days = Math.Max((selection.Range.To - selection.Range.From).TotalDays, selection.Compare is { } other
            ? (other.To - other.From).TotalDays : 0);
        var hasOlderDays = selection.Range.From < now.AddDays(-90) ||
            (selection.Compare is { } compare && compare.From < now.AddDays(-90));
        return selection.Bucket switch
        {
            "hour" when !hasOlderDays && days <= 14 => "hour",
            "day" when days <= 366 => "day",
            "week" => "week",
            "month" => "month",
            _ when selection.Bucket == "auto" && days <= 14 && !hasOlderDays => "hour",
            _ when days <= 120 || selection.Bucket == "hour" && days <= 366 => "day",
            _ => "week"
        };
    }

    internal static CodexAnalyticsUsage ReadUsage(CodexAnalyticsStore store, SqliteConnection connection,
        CodexAnalyticsSelection selection, CodexAnalyticsRange range, string bucket, SqliteTransaction? transaction = null)
    {
        using var command = FilteredCommand(connection, selection, range);
        command.Transaction = transaction;
        var cte = command.CommandText;
        command.CommandText = cte + $"SELECT {TotalsSql} FROM filtered";
        CodexAnalyticsTotals total;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            total = ReadTotals(reader, 0);
        }

        var bucketSql = bucket switch
        {
            "hour" => "strftime('%Y-%m-%dT%H:00:00Z', at_ms/1000, 'unixepoch')",
            "week" => "date(day, 'weekday 0', '-6 days')",
            "month" => "substr(day,1,7) || '-01'",
            _ => "day"
        };
        command.CommandText = cte + $"SELECT {bucketSql} AS bucket, {TotalsSql} FROM filtered GROUP BY 1 ORDER BY 1 LIMIT {MaxBuckets}";
        var points = ReadPoints(command);

        var groups = new Dictionary<string, List<CodexAnalyticsPoint>>();
        var orderSql = selection.Metric switch
        {
            "input" => "2",
            "cachedInput" => "3",
            "output" => "4",
            "reasoning" => "5",
            "responses" => "6",
            CodexCreditRateCard.Metric => "7",
            "uncachedInput" => "SUM(input) - SUM(cached_input)",
            _ => "SUM(input) + SUM(output)"
        };
        foreach (var dimension in selection.GroupBy ?? DistributionDimensions)
        {
            var group = dimension switch
            {
                "session" => "session_id",
                "project" or "root" or "relation" or "model" or "effort" or "role" or "speed" => dimension,
                _ => throw new ArgumentException("Invalid group dimension.")
            };
            command.CommandText = cte +
                $"SELECT {group}, {TotalsSql} FROM filtered GROUP BY 1 ORDER BY {orderSql} DESC, 1 COLLATE NOCASE, 1 LIMIT {MaxGroupRows}";
            groups.Add(dimension, ReadPoints(command));
        }
        var coverage = store.GetCoverage(connection, range.From, range.To, transaction);
        if (HasClippedArchive(command, cte, range))
            coverage = coverage with
            {
                Status = points.Count == 0 || coverage.Status == "unknown" ? "unknown" : "partial",
                Reasons = [.. coverage.Reasons, "archiveDayBoundary"]
            };
        return new(range, bucket, coverage, total, points, groups);
    }

    private static bool HasClippedArchive(SqliteCommand command, string cte, CodexAnalyticsRange range)
    {
        if (range.From.UtcDateTime.TimeOfDay == TimeSpan.Zero && range.To.UtcDateTime.TimeOfDay == TimeSpan.Zero)
            return false;
        // A whole-day archive row cannot be assigned to only a portion of that day.
        // Look for matching archived rows on at most the two clipped boundaries.
        command.CommandText = cte + "SELECT 1 FROM filtered WHERE at_ms IS NULL LIMIT 1";
        command.Parameters["$from"].Value = 0L;
        command.Parameters["$to"].Value = 0L;
        foreach (var boundary in new[] { range.From, range.To })
        {
            if (boundary.UtcDateTime.TimeOfDay == TimeSpan.Zero) continue;
            command.Parameters["$archiveFrom"].Value = Day(boundary);
            command.Parameters["$archiveTo"].Value = Day(boundary.AddDays(1));
            if (command.ExecuteScalar() is not null) return true;
        }
        return false;
    }

    internal static (List<CodexAnalyticsSession> Rows, string? NextCursor) ReadSessions(SqliteConnection connection,
        CodexAnalyticsSelection selection, int limit, string? cursor, SqliteTransaction? transaction = null)
    {
        using var command = FilteredCommand(connection, selection, selection.Range);
        command.Transaction = transaction;
        var cte = command.CommandText;
        var after = "";
        if (cursor is not null)
        {
            var split = cursor.IndexOf('.');
            if (split < 1 || !long.TryParse(cursor.AsSpan(0, split), CultureInfo.InvariantCulture, out var last) ||
                !IsPublicId(cursor[(split + 1)..])) throw new ArgumentException("Invalid cursor.");
            after = "WHERE last_ms < $last OR (last_ms = $last AND session_id > $afterId)";
            command.Parameters.AddWithValue("$last", last);
            command.Parameters.AddWithValue("$afterId", cursor[(split + 1)..]);
        }
        command.Parameters.AddWithValue("$limit", limit + 1);
        command.CommandText = cte + $"""
            , sessions AS (
                SELECT session_id, parent, root, relation, project, role, created_ms,
                    MAX(COALESCE(at_ms, unixepoch(day) * 1000)) AS last_ms,
                    MAX(at_ms) AS precise_last_ms, {TotalsSql}
                FROM filtered GROUP BY session_id
            )
            SELECT * FROM sessions {after} ORDER BY last_ms DESC, session_id LIMIT $limit
            """;

        using var reader = command.ExecuteReader();
        var rows = new List<CodexAnalyticsSession>();
        string? next = null;
        while (reader.Read())
        {
            if (rows.Count == limit) return (rows, next);
            var id = reader.GetString(0);
            rows.Add(new(id, Text(reader, 1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), Timestamp(reader, 6), Timestamp(reader, 8), ReadTotals(reader, 9)));
            next = reader.GetInt64(7).ToString(CultureInfo.InvariantCulture) + "." + id;
        }
        return (rows, null);
    }

    internal static Dictionary<string, string[]> ReadOptions(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        var options = new Dictionary<string, string[]>();
        foreach (var dimension in DistributionDimensions)
        {
            var source = dimension is "model" or "effort" or "speed" ? "usage_rows" : "threads";
            command.CommandText = $"SELECT DISTINCT COALESCE(NULLIF({dimension}, ''), 'unknown') AS value " +
                $"FROM {source} ORDER BY value COLLATE NOCASE, value LIMIT 200";
            using var reader = command.ExecuteReader();
            var values = new List<string>();
            while (reader.Read()) values.Add(reader.GetString(0));
            options.Add(dimension, values.ToArray());
        }
        return options;
    }

    // An interval uses local response timestamps. Quota matching validates source coverage separately.
    // json_each keeps parameters and SQL size bounded while SQLite searches both time indexes per interval.
    internal static IReadOnlyList<CodexAnalyticsTotals> ReadCreditIntervals(SqliteConnection connection,
        IReadOnlyList<CodexAnalyticsRange> ranges, SqliteTransaction? transaction = null)
    {
        if (ranges.Count == 0) return [];
        if (ranges.Count > 4096 || ranges.Any(range => range.To <= range.From))
            throw new ArgumentException("Invalid credit intervals.", nameof(ranges));

        CodexCreditRateCard.Register(connection);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var json = JsonSerializer.Serialize(ranges.Select(range => new object[]
        {
            CeilingUnixMilliseconds(range.From), CeilingUnixMilliseconds(range.To), ArchiveFrom(range), Day(range.To)
        }));
        command.Parameters.AddWithValue("$ranges", json);
        var precise = string.Format(CultureInfo.InvariantCulture, CreditExpression, "u.at_ms");
        var archived = string.Format(CultureInfo.InvariantCulture, CreditExpression, "NULL");
        command.CommandText = $"""
            WITH ranges AS MATERIALIZED (
                SELECT key AS ordinal, json_extract(value,'$[0]') AS from_ms, json_extract(value,'$[1]') AS to_ms,
                    json_extract(value,'$[2]') AS archive_from, json_extract(value,'$[3]') AS archive_to
                FROM json_each($ranges)
            ), rated AS (
                SELECT r.ordinal,u.input,u.cached_input,u.output,u.reasoning,1 AS responses,
                    COALESCE(u.speed,'unknown') AS speed,{precise} AS estimated_credits
                FROM ranges r CROSS JOIN responses u ON u.at_ms>=r.from_ms AND u.at_ms<r.to_ms
                UNION ALL
                SELECT r.ordinal,u.input,u.cached_input,u.output,u.reasoning,u.responses,
                    COALESCE(NULLIF(u.speed,''),'unknown') AS speed,{archived} AS estimated_credits
                FROM ranges r CROSS JOIN daily_usage u ON u.day>=r.archive_from AND u.day<r.archive_to
            )
            SELECT {TotalsSql}
            FROM ranges LEFT JOIN rated USING(ordinal)
            GROUP BY ordinal
            ORDER BY ordinal
            """;

        using var reader = command.ExecuteReader();
        var results = new List<CodexAnalyticsTotals>(ranges.Count);
        while (reader.Read()) results.Add(ReadTotals(reader, 0));
        return results;
    }

    private static SqliteCommand FilteredCommand(SqliteConnection connection, CodexAnalyticsSelection selection,
        CodexAnalyticsRange range)
    {
        CodexCreditRateCard.Register(connection);
        var command = connection.CreateCommand();
        var terms = new List<string>();
        foreach (var (dimension, value) in selection.Filters)
        {
            if (dimension == "root")
            {
                // A missing root retains the existing fallback to the row's own public ID.
                terms.Add("""
                     AND (t.root_id = (SELECT id FROM threads WHERE public_id=$root)
                          OR (t.public_id=$root AND rt.id IS NULL))
                    """);
            }
            else
            {
                var column = dimension switch
                {
                    "project" => "t.project",
                    "session" => "t.public_id",
                    "relation" => "t.relation",
                    "role" => "t.role",
                    "model" => "u.model",
                    "effort" => "u.effort",
                    "speed" => "u.speed",
                    _ => throw new ArgumentException("Invalid dimension.")
                };
                terms.Add(value == "unknown" && dimension is not "session"
                    ? $" AND ({column} = ${dimension} OR {column} IS NULL OR {column} = '')"
                    : $" AND {column} = ${dimension}");
            }
            command.Parameters.AddWithValue("$" + dimension, value);
        }
        // Archived rows represent entire UTC days. Include only days fully within the range.
        command.Parameters.AddWithValue("$archiveFrom", ArchiveFrom(range));
        command.Parameters.AddWithValue("$archiveTo", Day(range.To));
        command.Parameters.AddWithValue("$from", range.From.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$to", range.To.ToUnixTimeMilliseconds());
        // Keep cohort queries time-first. A project can contain many threads, and a
        // thread-first plan without a usable composite index repeats the whole time range for each one.
        // An exact session has just one matching thread and can use the composite indexes.
        var threadJoin = selection.Filters.ContainsKey("session") ? "JOIN" : "CROSS JOIN";
        var precise = SelectUsage("responses", "u.at_ms", "1", "u.at_ms >= $from AND u.at_ms < $to");
        var archived = SelectUsage("daily_usage", "NULL", "u.responses", "u.day >= $archiveFrom AND u.day < $archiveTo");
        command.CommandText = $"WITH filtered AS ({precise} UNION ALL {archived})\n";
        return command;

        string SelectUsage(string table, string timestamp, string responses, string rangeSql) => $"""
            SELECT u.day, {timestamp} AS at_ms, u.input, u.cached_input, u.output, u.reasoning, {responses} AS responses,
                t.public_id AS session_id, pt.public_id AS parent, COALESCE(rt.public_id,t.public_id) AS root,
                t.created_ms, COALESCE(NULLIF(t.project,''),'unknown') AS project,
                COALESCE(NULLIF(t.relation,''),'unknown') AS relation, COALESCE(NULLIF(t.role,''),'unknown') AS role,
                COALESCE(NULLIF(u.model,''),'unknown') AS model, COALESCE(NULLIF(u.effort,''),'unknown') AS effort,
                COALESCE(NULLIF(u.speed,''),'unknown') AS speed,
                {string.Format(CultureInfo.InvariantCulture, CreditExpression, timestamp)} AS estimated_credits
            FROM {table} u
            {threadJoin} threads t ON t.id = u.thread_id
            LEFT JOIN threads pt ON pt.id = t.parent_id
            LEFT JOIN threads rt ON rt.id = t.root_id
            WHERE {rangeSql}{string.Concat(terms)}
            """;
    }

    private static string ArchiveFrom(CodexAnalyticsRange range) =>
        Day(range.From.UtcDateTime.TimeOfDay == TimeSpan.Zero ? range.From : range.From.AddDays(1));
    private static long CeilingUnixMilliseconds(DateTimeOffset time) =>
        time.ToUnixTimeMilliseconds() + (time.Ticks % TimeSpan.TicksPerMillisecond == 0 ? 0 : 1);
    private static string Day(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? Text(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static DateTimeOffset? Timestamp(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(index));
    private static CodexAnalyticsTotals ReadTotals(SqliteDataReader reader, int index) =>
        new(reader.GetInt64(index), reader.GetInt64(index + 1), reader.GetInt64(index + 2),
            reader.GetInt64(index + 3), reader.GetInt64(index + 4),
            reader.IsDBNull(index + 5) ? null : Math.Round((decimal)reader.GetDouble(index + 5), 8),
            reader.GetInt64(index + 6), reader.GetInt64(index + 7));

    private static List<CodexAnalyticsPoint> ReadPoints(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var points = new List<CodexAnalyticsPoint>();
        while (reader.Read())
            if (!reader.IsDBNull(0))
                points.Add(new(reader.GetString(0), ReadTotals(reader, 1)));
        return points;
    }
}
