using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Operations;

internal sealed record CodexActivityData(
    string Scope, bool IsComplete, int? TodaySessions, int? SevenDaySessions, int? ActiveSessions,
    long? TodayTokens, long? SevenDayTokens, CodexActivityTokenTotals? TodayBreakdown,
    CodexActivityTokenTotals? SevenDayBreakdown, CodexActivityDimension[] Projects,
    CodexActivityDimension[] Models, CodexActivityDimension[] Reasoning, CodexActivityDimension[] Origins,
    CodexActivityDay[] Days, CodexActivityHour[] Hours, CodexActivityAccount? Account)
{
    [JsonIgnore]
    public CodexActivityDay[] FourteenDayHistory { get; init; } = [];

    [JsonIgnore]
    public bool FourteenDayHistoryComplete { get; init; }
}

internal sealed record CodexActivityDimension(string Name, long Tokens, int Sessions);
internal sealed record CodexActivityDay(DateOnly Date, long Tokens, int Sessions);
internal sealed record CodexActivityHour(int Hour, long Tokens);
internal sealed record CodexActivityAccount(
    long? LifetimeTokens, long? PeakDailyTokens, long? LongestRunningTurnSec, long? CurrentStreakDays,
    long? LongestStreakDays, CodexActivityAccountDay[]? Days, DateTimeOffset RetrievedAt, bool IsStale = false);
internal sealed record CodexActivityAccountDay(DateOnly Date, long Tokens);

internal sealed record CodexActivityTokenTotals(long InputTokens, long OutputTokens, long CachedInputTokens, long ReasoningOutputTokens)
{
    public long TotalTokens => InputTokens + OutputTokens;
    public static CodexActivityTokenTotals Zero { get; } = new(0, 0, 0, 0);
    public static CodexActivityTokenTotals operator +(CodexActivityTokenTotals left, CodexActivityTokenTotals right) =>
        new(left.InputTokens + right.InputTokens, left.OutputTokens + right.OutputTokens,
            left.CachedInputTokens + right.CachedInputTokens, left.ReasoningOutputTokens + right.ReasoningOutputTokens);
}

internal sealed record CodexActivityBucket(DateOnly Date, int Hour, string Model, string Reasoning, CodexActivityTokenTotals Tokens);

internal static class CodexActivityProjection
{
    internal const int HistoryDays = 14;
    internal static TimeZoneInfo Stockholm { get; } = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    internal static CodexActivityData Unknown(CodexActivityAccount? account) =>
        new("local", false, null, null, null, null, null, null, null, [], [], [], [], [], [], account);

    internal static CodexActivityData Build(IEnumerable<CodexActivityRolloutState> rollouts, DateTimeOffset now, bool isComplete,
        CodexActivityAccount? account, bool? historyComplete = null)
    {
        var today = LocalDate(now);
        var first = today.AddDays(-6);
        var historyStart = HistoryStart(now);
        // Copies/rotated duplicates contain the same session. Prefer the latest verifiable effort,
        // then the greatest committed prefix. Never sum two versions of a session.
        var sessions = rollouts.Where(file => file.SessionHash is not null && file.CreatedAt <= now)
            .GroupBy(file => file.SessionHash, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(file => file.LastUsageAt)
                .ThenByDescending(file => file.Offset).First()).ToArray();
        var historyBuckets = sessions.SelectMany(session => session.Buckets.Where(bucket => bucket.Date >= historyStart && bucket.Date <= today)
            .Select(bucket => (Session: session, Bucket: bucket))).ToArray();
        var buckets = historyBuckets.Where(pair => pair.Bucket.Date >= first).ToArray();
        var daily = Enumerable.Range(0, HistoryDays).Select(index =>
        {
            var date = historyStart.AddDays(index);
            return new CodexActivityDay(date, historyBuckets.Where(b => b.Bucket.Date == date).Sum(b => b.Bucket.Tokens.TotalTokens),
                sessions.Count(session => HasActivityOn(session, date)));
        }).ToArray();
        var activeSessions = sessions.Where(session =>
            (session.CreatedAt is { } started && LocalDate(started) >= first) ||
            session.Buckets.Any(bucket => bucket.Date >= first && bucket.Date <= today)).ToArray();
        var todayBreakdown = Sum(buckets.Where(b => b.Bucket.Date == today).Select(b => b.Bucket.Tokens));
        var weekBreakdown = Sum(buckets.Select(b => b.Bucket.Tokens));
        var projects = DimensionsFor(activeSessions, buckets, ProjectName);
        var origins = DimensionsFor(activeSessions, buckets, file => file.Origin);
        var models = buckets.GroupBy(pair => pair.Bucket.Model).Select(group =>
            new CodexActivityDimension(group.Key, group.Sum(pair => pair.Bucket.Tokens.TotalTokens),
                group.Select(pair => pair.Session.SessionHash).Distinct().Count())).OrderByDescending(row => row.Tokens).ToArray();
        var reasoning = buckets.GroupBy(pair => pair.Bucket.Reasoning).Select(group =>
            new CodexActivityDimension(group.Key, group.Sum(pair => pair.Bucket.Tokens.TotalTokens),
                group.Select(pair => pair.Session.SessionHash).Distinct().Count())).OrderByDescending(row => row.Tokens).ToArray();
        var hours = Enumerable.Range(0, 24).Select(hour => new CodexActivityHour(hour,
            buckets.Where(b => b.Bucket.Date == today && b.Bucket.Hour == hour).Sum(b => b.Bucket.Tokens.TotalTokens))).ToArray();
        var confirmedHistory = historyComplete ?? isComplete;
        return new("local", isComplete, daily[^1].Sessions, activeSessions.Length, null, todayBreakdown.TotalTokens,
            weekBreakdown.TotalTokens, todayBreakdown, weekBreakdown, projects, models, reasoning, origins, daily[^7..], hours, account)
        {
            FourteenDayHistory = confirmedHistory ? daily : [],
            FourteenDayHistoryComplete = confirmedHistory
        };
    }

    internal static DateOnly HistoryStart(DateTimeOffset now) => LocalDate(now).AddDays(1 - HistoryDays);

    internal static DateOnly LocalDate(DateTimeOffset utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, Stockholm).DateTime);

    private static bool HasActivityOn(CodexActivityRolloutState session, DateOnly date) =>
        (session.CreatedAt is { } started && LocalDate(started) == date) || session.Buckets.Any(bucket => bucket.Date == date);

    private static CodexActivityTokenTotals Sum(IEnumerable<CodexActivityTokenTotals> values) =>
        values.Aggregate(CodexActivityTokenTotals.Zero, (total, row) => total + row);

    private static CodexActivityDimension[] DimensionsFor(CodexActivityRolloutState[] sessions,
        (CodexActivityRolloutState Session, CodexActivityBucket Bucket)[] buckets,
        Func<CodexActivityRolloutState, string> key)
    {
        var tokens = buckets.GroupBy(pair => key(pair.Session), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(pair => pair.Bucket.Tokens.TotalTokens), StringComparer.OrdinalIgnoreCase);
        return sessions.GroupBy(key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CodexActivityDimension(group.Key, tokens.GetValueOrDefault(group.Key), group.Count()))
            .OrderByDescending(row => row.Tokens).ThenByDescending(row => row.Sessions).ThenBy(row => row.Name).ToArray();
    }

    private static string ProjectName(CodexActivityRolloutState state)
    {
        if (state.Projects.Count > 1) return "Flera BQ-projekt";
        return state.Projects.SingleOrDefault() ?? state.InitialLocation;
    }

    internal static CodexActivityAccount? ReadAccount(JsonElement response, DateTimeOffset now)
    {
        if (!TryObject(response, "summary", out var summary))
            return null;

        CodexActivityAccountDay[]? days = null;
        if (response.TryGetProperty("dailyUsageBuckets", out var daily) && daily.ValueKind == JsonValueKind.Array)
        {
            var parsed = new Dictionary<DateOnly, long>();
            foreach (var row in daily.EnumerateArray().Take(365))
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("startDate", out var dateValue) ||
                    dateValue.ValueKind != JsonValueKind.String ||
                    !DateOnly.TryParseExact(dateValue.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                    Integer(row, "tokens") is not { } count) continue;
                parsed[date] = count;
            }

            days = parsed.OrderBy(pair => pair.Key).TakeLast(30).Select(pair => new CodexActivityAccountDay(pair.Key, pair.Value)).ToArray();
        }

        return new(Integer(summary, "lifetimeTokens"), Integer(summary, "peakDailyTokens"), Integer(summary, "longestRunningTurnSec"),
            Integer(summary, "currentStreakDays"), Integer(summary, "longestStreakDays"), days, now);
    }

    private static long? Integer(JsonElement parent, string key) =>
        parent.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) &&
        number >= 0 ? number : null;

    private static bool TryObject(JsonElement parent, string key, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;
    }
}
