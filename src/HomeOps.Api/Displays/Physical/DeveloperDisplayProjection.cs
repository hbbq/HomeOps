using System.Text.Json;
using System.Text.Json.Serialization;
using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;

namespace HomeOps.Api.Displays.Physical;

// Project display values and opaque context IDs. Upstream identities, diagnostics and raw rows stay on the host.
internal static class DeveloperDisplayProjection
{
    private const int ActivityDays = 14;
    private const int CostDays = 30;
    private const int WeeklyMinutes = 7 * 24 * 60;
    private const string WeeklyMeter = "seven_day";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly char[] NameSeparators = [' ', '-', '_', '/'];

    internal static byte[] ProjectOverview(OperationsSnapshot snapshot, int? officeTemperaturePointId = null,
        string? contextualLayout = null, CodexDeveloperSummary? codexMonitor = null)
    {
        var sources = snapshot.Sources;
        var now = snapshot.ServerTime;
        var today = CodexActivityProjection.LocalDate(now);
        var codex = Use(sources.GetValueOrDefault("codexActivity"));
        var waka = Use(sources.GetValueOrDefault("wakaTime"));
        var local = Use(sources.GetValueOrDefault("gitLocal"));
        var github = Use(sources.GetValueOrDefault("gitHub"));

        var summary = codexMonitor ?? CodexDeveloperSummary.Unknown;
        ContextualPanel[]? panels = null;
        if (contextualLayout is "a" or "b" or "c")
        {
            panels = new[]
                {
                    DeveloperPrinterContext.Project(snapshot), CodexWaitingContext(summary.At(now), now),
                    DeveloperVacuumContext.Project(snapshot)
                }
                .OfType<ContextualPanel>().ToArray();
        }
        return JsonSerializer.SerializeToUtf8Bytes(new Feed(
            snapshot.ServerTime,
            Status(sources, now, officeTemperaturePointId),
            Capacity(Use(sources.GetValueOrDefault("codexCapacity")), now),
            new
            {
                codex = Series(codex, today, codex?.Data is CodexActivityData codexData
                    ? CodexDays(codexData) : []),
                wakaTime = Series(waka, today, waka?.Data is WakaTimeData wakaData
                    ? wakaData.FourteenDayHistory.Select(day => new ValueDay(day.Date, day.Seconds)) : []),
                localCommits = Series(local, today, local?.Data is LocalGitDevelopmentData localData
                    ? localData.Days.Select(day => new ValueDay(day.Date,
                        localData.HistoryComplete || day.Commits > 0 ? day.Commits : null, !localData.HistoryComplete)) : []),
                githubCommits = Series(github, today, github?.Data is GitHubTelemetry githubData
                    ? githubData.Days.Select(day => new ValueDay(day.Date, day.Commits)) : [])
            },
            Costs(Use(sources.GetValueOrDefault("openAiUsage")), DateOnly.FromDateTime(now.UtcDateTime)),
            panels is { Length: > 0 } ? contextualLayout : null,
            panels is { Length: > 0 } ? panels : null, summary), Json);
    }

    private static ContextualPanel? CodexWaitingContext(CodexDeveloperSummary summary, DateTimeOffset now) =>
        summary is { FreshUntil: { } expiresAt, InputSessions: > 0, WaitingSessions.Length: > 0 } && now < expiresAt
            ? new ContextualPanel("codex-waiting-for-input", 75, "fresh", expiresAt, expiresAt,
                new { count = summary.InputSessions, sessions = summary.WaitingSessions })
            : null;

    private static object Status(IReadOnlyDictionary<string, OperationsSourceSnapshot> sources,
        DateTimeOffset now, int? officePointId)
    {
        var home = Use(sources.GetValueOrDefault("home"));
        var weather = Use(sources.GetValueOrDefault("weather"));
        var forecast = Use(sources.GetValueOrDefault("forecast"));
        var indoorCandidates = (home?.Data as HomeOperationsData)?.OverviewMeasurements.Where(point =>
            point.Kind == "temperature" && (officePointId is { } id ? point.PointId == id : IsOffice(point.DeviceName)))
            .Take(2).ToArray();
        var indoor = indoorCandidates is [var point] ? point : null;
        var outdoor = (weather?.Data as WeatherOperationsData)?.Measurements.FirstOrDefault(point => point.Kind == "temperature");
        var weatherSymbol = Freshness(forecast) == "fresh" && forecast?.Data is ForecastOperationsData forecastData
            ? forecastData.Periods.Where(period => period.WeatherSymbol is >= 1 and <= 27 &&
                      period.ValidTime >= now.AddHours(-1) && period.ValidTime <= now.AddHours(2))
                .MinBy(period => Math.Abs((period.ValidTime - now).TotalSeconds))?.WeatherSymbol
            : null;

        return new
        {
            indoorTemperature = indoor?.Value,
            indoorFreshness = MeasurementFreshness(home, indoor),
            outdoorTemperature = outdoor?.Value,
            outdoorFreshness = MeasurementFreshness(weather, outdoor),
            weatherSymbol
        };
    }

    private static bool IsOffice(string name) => name.Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries)
        .Any(part => part.Equals("office", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("kontor", StringComparison.OrdinalIgnoreCase));

    private static string MeasurementFreshness(OperationsSourceSnapshot? source, OperationsMeasurement? point) =>
        point is null ? "unknown" : point.Stale ? "stale" : Freshness(source);

    private static IEnumerable<ValueDay> CodexDays(CodexActivityData data) => data.UsesSharedHistory
        ? data.ComparisonDays.Select(day => new ValueDay(day.Date, day.Breakdown?.TotalTokens, day.Partial))
        : (data.FourteenDayHistoryComplete ? data.FourteenDayHistory : data.IsComplete ? data.Days : [])
            .Select(day => new ValueDay(day.Date, day.Tokens));

    private static object Series(OperationsSourceSnapshot? source, DateOnly today, IEnumerable<ValueDay> reported)
    {
        var values = reported.ToDictionary(day => day.Date);
        var days = Calendar(today, ActivityDays).Select(date => values.GetValueOrDefault(date) ?? new(date, null)).ToArray();
        return new
        {
            freshness = Freshness(source),
            today = days[^1].Incomplete ? null : days[^1].Value,
            total = days.All(day => day.Value.HasValue && !day.Incomplete) ? days.Sum(day => day.Value) : null,
            days
        };
    }

    private static object? Capacity(OperationsSourceSnapshot? source, DateTimeOffset now)
    {
        if (source is null) return null;
        return new
        {
            source.Status, source.Availability, source.Freshness, source.LastObservationAt,
            data = source.Data is CodexCapacityData data ? WeeklyCapacity(data, source.LastObservationAt, now) : null
        };
    }

    private static object WeeklyCapacity(CodexCapacityData data, DateTimeOffset? observation, DateTimeOffset now)
    {
        var weekly = data.Windows.Where(window => window.WindowMinutes == WeeklyMinutes)
            .OrderByDescending(window => window.ResetsAt > now)
            .ThenByDescending(window => window.Id is "codex/primary" or "codex/secondary")
            .FirstOrDefault();
        return new
        {
            source = data.Source is "appServer" or "agentController" ? data.Source : null,
            windows = weekly is null ? [] : new[]
            {
                new { id = WeeklyMeter, weekly.UsedPercent, weekly.RemainingPercent, weekly.WindowMinutes, weekly.ResetsAt }
            },
            history = weekly is null ? [] : WeeklyHistory(data.History, weekly, observation, now),
            credits = data.Credits is { } credits ? new { credits.Unlimited, credits.Balance } : null,
            data.ResetCreditsAvailable
        };
    }

    private static CapacityDayPoint[] WeeklyHistory(IReadOnlyList<CodexCapacityPoint> points, CodexCapacityWindow weekly,
        DateTimeOffset? observation, DateTimeOffset now)
    {
        if (weekly.ResetsAt is not { } reset || observation is not { } observed) return [];
        var begin = reset.AddMinutes(-WeeklyMinutes);
        var segment = 0;
        CodexCapacityPoint? previous = null;
        var history = new List<CapacityDayPoint>();
        foreach (var point in points.Where(point => point.WindowId == weekly.Id && point.UsedPercent is >= 0 and <= 100 &&
            point.ResetsAt is { } pointReset && Math.Abs((pointReset - reset).TotalSeconds) <= 2 &&
            point.Timestamp >= begin && point.Timestamp < reset && point.Timestamp <= observed && point.Timestamp <= now)
            .OrderBy(point => point.Timestamp))
        {
            // The cached Codex history retains the last observation of each hour. Do not bridge holes in that history.
            if (previous is not null && (point.Timestamp - previous.Timestamp >= TimeSpan.FromHours(2) ||
                point.UsedPercent < previous.UsedPercent))
                segment++;
            history.Add(new(point.Timestamp, WeeklyMeter, point.UsedPercent, point.ResetsAt!.Value, segment));
            previous = point;
        }
        return history.TakeLast(192).ToArray();
    }

    private static object Costs(OperationsSourceSnapshot? source, DateOnly today)
    {
        var data = source?.Data as OpenAiUsageData;
        var reported = data?.Days.ToDictionary(day => day.Date) ?? [];
        var current = reported.ContainsKey(today);
        return new
        {
            freshness = Freshness(source),
            lastSevenDays = current ? Money(data!.LastSevenDays) : null,
            lastThirtyDays = current ? Money(data!.LastThirtyDays) : null,
            monthToDate = current ? Money(data!.MonthToDate) : null,
            coverage = new
            {
                lastSevenDays = current && data!.Coverage.LastSevenDays,
                lastThirtyDays = current && data!.Coverage.LastThirtyDays,
                monthToDate = current && data!.Coverage.MonthToDate
            },
            days = Calendar(today, CostDays).Select(date =>
            {
                var day = reported.GetValueOrDefault(date);
                var amounts = day?.Reported == true ? Money(day.Amounts) : null;
                return new { date, amounts = day?.Complete == true || amounts is { Length: > 0 } ? amounts : null,
                    complete = day?.Complete == true };
            })
        };
    }

    private static CostAmount[] Money(OpenAiMoney[] amounts) => amounts
        .Where(amount => amount.Currency is { Length: 3 } && amount.Currency.All(char.IsAsciiLetterUpper))
        .Take(8).Select(amount => new CostAmount(amount.Currency, amount.Amount)).ToArray();

    private static OperationsSourceSnapshot? Use(OperationsSourceSnapshot? source) =>
        source?.Status is "disabled" or "notConfigured" ? source with { Data = null } : source;

    private static string Freshness(OperationsSourceSnapshot? source) => source?.Data is null ? "unknown" :
        source.Status == "offline" || source.Availability == "offline" || source.Freshness == "stale" ? "stale" :
        source.Freshness == "fresh" ? "fresh" : "unknown";

    private static IEnumerable<DateOnly> Calendar(DateOnly today, int count) =>
        Enumerable.Range(1 - count, count).Select(today.AddDays);

    private sealed record Feed(DateTimeOffset ServerTime, object Status, object? CodexCapacity, object Activity, object OpenAi,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContextualLayout,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ContextualPanel[]? ContextualPanels, CodexDeveloperSummary CodexMonitor);

    private sealed record ValueDay(DateOnly Date, decimal? Value, bool Incomplete = false);
    private sealed record CapacityDayPoint(DateTimeOffset Timestamp, string WindowId, decimal UsedPercent,
        DateTimeOffset ResetsAt, int Segment);
    private sealed record CostAmount(string Currency, decimal Amount);
}
