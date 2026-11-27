using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class WakaTimeOptions : OperationsSourceOptions
{
    public string? OAuthAccessToken { get; set; }
}

internal sealed class WakaTimeSource(IOptions<OperationsOptions> options, IHttpClientFactory clients, TimeProvider clock)
    : IOperationsSource
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");
    private readonly WakaTimeOptions _options = options.Value.WakaTime;
    private DateTimeOffset? _retryAt;

    public string Key => "wakaTime";
    public OperationsSourceOptions Options => _options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var token = _options.OAuthAccessToken?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            return new(null, null, NotConfigured: true);
        }
        if (!token.StartsWith("waka_tok_", StringComparison.Ordinal))
        {
            // The plugin key is a write credential. It is never transmitted by this reader.
            return new(null, null, NotConfigured: true);
        }

        var now = clock.GetUtcNow();
        if (_retryAt is { } deadline && deadline > now)
        {
            throw new HttpRequestException("WakaTime telemetry is waiting for the next permitted request.");
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Stockholm).DateTime);
        var start = today.AddDays(-6);
        var uri = new Uri(FormattableString.Invariant(
            $"https://wakatime.com/api/v1/users/current/summaries?start={start:yyyy-MM-dd}&end={today:yyyy-MM-dd}&timezone=Europe%2FStockholm"));
        using var client = clients.CreateClient("OperationsWakaTime");
        try
        {
            using var document = await TelemetryHttp.GetAsync(client, uri, token, clock, cancellationToken);
            var payload = Project(document.RootElement, start, today, now, token);
            _retryAt = null;
            var fetchedAt = clock.GetUtcNow();
            return new(payload, payload.ReportedThrough ?? fetchedAt, SucceededAt: fetchedAt);
        }
        catch (TelemetryRequestException error)
        {
            _retryAt = error.RetryAt;
            throw;
        }
    }

    internal static WakaTimeData Project(JsonElement root, DateOnly start, DateOnly today, DateTimeOffset now, string token)
    {
        var summaries = new Dictionary<DateOnly, WakaSummary>();
        foreach (var summary in TelemetryHttp.Array(root, "data").EnumerateArray())
        {
            if (summary.ValueKind != JsonValueKind.Object ||
                !summary.TryGetProperty("range", out var range) ||
                !DateOnly.TryParseExact(TelemetryHttp.String(range, "date"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                date < start || date > today ||
                !summary.TryGetProperty("grand_total", out var total) ||
                Seconds(total) is not { } seconds)
            {
                throw new InvalidDataException("Incomplete WakaTime summary.");
            }
            var timezone = TelemetryHttp.String(range, "timezone");
            if (timezone is not null && timezone != Stockholm.Id)
            {
                throw new InvalidDataException("WakaTime returned a different calendar timezone.");
            }

            DateTimeOffset? endTime = DateTimeOffset.TryParse(TelemetryHttp.String(range, "end"),
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed <= now ? parsed : now : null;
            if (!summaries.TryAdd(date, new(date, seconds, endTime,
                    Dimensions(summary, "projects", token), Dimensions(summary, "editors", token), Ai(total))))
            {
                throw new InvalidDataException("Repeated WakaTime summary date.");
            }
        }

        var days = Enumerable.Range(0, today.DayNumber - start.DayNumber + 1).Select(index =>
        {
            var date = start.AddDays(index);
            return new WakaTimeDay(date, summaries.GetValueOrDefault(date)?.Seconds);
        }).ToArray();
        var projects = Aggregate(summaries.Values.SelectMany(day => day.Projects));
        var editors = Aggregate(summaries.Values.SelectMany(day => day.Editors));
        var todaySummary = summaries.GetValueOrDefault(today);
        return new WakaTimeData(todaySummary?.Seconds,
            summaries.Count > 0 ? summaries.Values.Sum(day => day.Seconds) : null,
            days, projects, editors, todaySummary?.Ai, "Europe/Stockholm",
            days.All(day => day.Seconds is not null),
            summaries.Values.Select(day => day.ReportedThrough).DefaultIfEmpty().Max());
    }

    private static WakaTimeAi? Ai(JsonElement total)
    {
        var value = new WakaTimeAi(TelemetryHttp.NonNegativeInteger(total, "ai_sessions"),
            TelemetryHttp.NonNegativeInteger(total, "ai_additions"),
            TelemetryHttp.NonNegativeInteger(total, "ai_deletions"),
            TelemetryHttp.NonNegativeInteger(total, "human_additions"),
            TelemetryHttp.NonNegativeInteger(total, "human_deletions"));
        return value.Sessions is null && value.AiAdditions is null && value.AiDeletions is null &&
            value.HumanAdditions is null && value.HumanDeletions is null ? null : value;
    }

    private static decimal? Seconds(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("total_seconds", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var seconds) && seconds >= 0
            ? seconds : null;

    private static WakaTimeDuration[] Dimensions(JsonElement summary, string name, string token)
    {
        if (!summary.TryGetProperty(name, out var group) || group.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return group.EnumerateArray()
            .Select(item => (Name: TelemetryHttp.DisplayName(TelemetryHttp.String(item, "name"), token), Seconds: Seconds(item)))
            .Where(item => item.Name is not null && item.Seconds is not null)
            .Select(item => new WakaTimeDuration(item.Name!, item.Seconds!.Value))
            .ToArray();
    }

    private static WakaTimeDuration[] Aggregate(IEnumerable<WakaTimeDuration> dimensions) => dimensions
        .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
        .Select(group => new WakaTimeDuration(group.Key, group.Sum(item => item.Seconds)))
        .OrderByDescending(item => item.Seconds)
        .ThenBy(item => item.Name, StringComparer.Ordinal)
        .Take(20)
        .ToArray();

    private sealed record WakaSummary(DateOnly Date, decimal Seconds, DateTimeOffset? ReportedThrough,
        WakaTimeDuration[] Projects, WakaTimeDuration[] Editors, WakaTimeAi? Ai);
}

internal sealed record WakaTimeData(decimal? TodaySeconds, decimal? SevenDaySeconds, WakaTimeDay[] Days,
    WakaTimeDuration[] Projects, WakaTimeDuration[] Editors, WakaTimeAi? Ai, string Timezone, bool Complete,
    DateTimeOffset? ReportedThrough);
internal sealed record WakaTimeDay(DateOnly Date, decimal? Seconds);
internal sealed record WakaTimeDuration(string Name, decimal Seconds);
internal sealed record WakaTimeAi(long? Sessions, long? AiAdditions, long? AiDeletions,
    long? HumanAdditions, long? HumanDeletions);
