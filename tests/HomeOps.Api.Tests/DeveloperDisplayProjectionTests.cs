using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DeveloperDisplayProjectionTests
{
    // Stockholm is already on the next day after the spring clock change, while billing is still on UTC.
    private static readonly DateTimeOffset Now = new(2026, 3, 29, 22, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly LocalToday = new(2026, 3, 30);
    private static readonly DateOnly BillingToday = new(2026, 3, 29);

    [Fact]
    public void ActivityHasOneSharedCalendarAndOnlyTotalsCoveredPeriods()
    {
        var dates = Enumerable.Range(-13, 14).Select(LocalToday.AddDays).ToArray();
        var codex = new CodexActivityData("local", true, 0, null, null, 0, null, null, null,
            [new("private-project", 50, 1)], [], [], [], [], [], null)
        {
            FourteenDayHistory = dates.Select((day, index) => new CodexActivityDay(day, index == 13 ? 0 : 5, 1)).ToArray(),
            FourteenDayHistoryComplete = true
        };
        var waka = new WakaTimeData(12, null, [], [new("private-waka-project", 12)], [], null,
            "Europe/Stockholm", false, Now)
        {
            FourteenDayHistory = dates.Select((day, index) => new WakaTimeDay(day, index == 2 ? null : 12)).ToArray()
        };
        var local = new LocalGitDevelopmentData(null, null, null, null, null, null, null, null, false, null,
            0, 0, 0, 0, false, false, 0, 0, 0, [],
            dates.Select(day => new LocalGitDay(day, 9, null, 0, null, null, null, null, false)).ToArray(), [], []);
        var github = new GitHubTelemetry(null, null, null, null, null, null, 1, 1, false, [],
            dates.Select(day => new GitHubDayTelemetry(day, 2, null, null, null, null, null, null, null)).ToArray(),
            [], null, 1, 0, 0);
        using var display = Project(new()
        {
            ["codexActivity"] = Source(codex), ["wakaTime"] = Source(waka, "stale"),
            ["gitLocal"] = Source(local), ["gitHub"] = Source(github)
        });
        var activity = display.RootElement.GetProperty("activity");
        foreach (var series in activity.EnumerateObject())
        {
            var days = series.Value.GetProperty("days").EnumerateArray().ToArray();
            Assert.Equal(14, days.Length);
            Assert.Equal(dates.Select(day => day.ToString("yyyy-MM-dd")),
                days.Select(day => day.GetProperty("date").GetString()));
        }

        Assert.Equal(0, activity.GetProperty("codex").GetProperty("today").GetInt64());
        Assert.Equal(65, activity.GetProperty("codex").GetProperty("total").GetInt64());
        Assert.Equal(12, activity.GetProperty("wakaTime").GetProperty("today").GetInt32());
        Assert.Equal(JsonValueKind.Null, activity.GetProperty("wakaTime").GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, activity.GetProperty("wakaTime").GetProperty("days")[2].GetProperty("value").ValueKind);
        Assert.Equal("stale", activity.GetProperty("wakaTime").GetProperty("freshness").GetString());
        Assert.Equal(JsonValueKind.Null, activity.GetProperty("localCommits").GetProperty("total").ValueKind);
        Assert.Equal(28, activity.GetProperty("githubCommits").GetProperty("total").GetInt32());
        Assert.DoesNotContain("private-", display.RootElement.GetRawText());
    }

    [Fact]
    public void BillingPreservesCurrencyPartialCoverageAndReportedZeros()
    {
        var costs = new OpenAiUsageData([new("USD", 99.71m)], [new("USD", 2.3m), new("EUR", 1)],
            [new("USD", 5m)], [new("USD", 2.3m)],
            [new(BillingToday.AddDays(-3), [], true) { Complete = true },
             new(BillingToday.AddDays(-2), [], true),
             new(BillingToday.AddDays(-1), [new("USD", 2.3m)], true) { Complete = true },
             new(BillingToday, [], false)],
            [new("private-project", [])], [], [], false, "UTC", Now.AddDays(-1),
            new(false, false, true, false), ["private-section"]);
        using var display = Project(new() { ["openAiUsage"] = Source(costs, "offline") });
        var openAi = display.RootElement.GetProperty("openAi");
        var days = openAi.GetProperty("days");
        Assert.Equal(30, days.GetArrayLength());
        Assert.Equal("2026-02-28", days[0].GetProperty("date").GetString());
        Assert.Equal("2026-03-29", days[29].GetProperty("date").GetString());
        Assert.Equal(JsonValueKind.Null, days[0].GetProperty("amounts").ValueKind);
        Assert.Equal(0, days[26].GetProperty("amounts").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, days[27].GetProperty("amounts").ValueKind);
        Assert.Equal(2.3m, days[28].GetProperty("amounts")[0].GetProperty("amount").GetDecimal());
        Assert.Equal(JsonValueKind.Null, days[29].GetProperty("amounts").ValueKind);
        Assert.False(openAi.GetProperty("coverage").GetProperty("lastSevenDays").GetBoolean());
        Assert.True(openAi.GetProperty("coverage").GetProperty("lastThirtyDays").GetBoolean());
        Assert.Equal("EUR", openAi.GetProperty("lastSevenDays")[1].GetProperty("currency").GetString());
        Assert.Equal("stale", openAi.GetProperty("freshness").GetString());
        Assert.DoesNotContain("99.71", openAi.GetRawText());
        Assert.DoesNotContain("private-", openAi.GetRawText());

        using var rolled = Project(new() { ["openAiUsage"] = Source(costs) }, now: Now.AddHours(2));
        var nextDay = rolled.RootElement.GetProperty("openAi");
        Assert.Equal(JsonValueKind.Null, nextDay.GetProperty("lastSevenDays").ValueKind);
        Assert.Equal(2.3m, nextDay.GetProperty("days")[27].GetProperty("amounts")[0].GetProperty("amount").GetDecimal());
    }

    [Fact]
    public void CapacityRetainsOnlyTheCurrentWeeklyMeterAndBreaksHistoryGaps()
    {
        var reset = Now.AddDays(1);
        const string meter = "codex/primary";
        var data = new CodexCapacityData("appServer", [new("private-short-meter", "Private", 30, 70, 300, reset, null),
            new(meter, "Private", 67, 33, 10080, reset, null)],
            [new(Now.AddHours(-6), 5, meter, "Private") { ResetsAt = reset },
             new(Now.AddHours(-5), 10, meter, "Private") { ResetsAt = reset },
             new(Now.AddHours(-3), 15, meter, "Private") { ResetsAt = reset },
             new(Now.AddHours(-2), 8, meter, "Private") { ResetsAt = reset },
             new(Now.AddHours(-1), 8, meter, "Private") { ResetsAt = reset.AddDays(-7) },
             new(Now.AddHours(-1), 8, "private-short-meter", "Private") { ResetsAt = reset }],
            new(true, false, 57), 3, true);
        using var display = Project(new() { ["codexCapacity"] = Source(data) });
        var capacity = display.RootElement.GetProperty("codexCapacity").GetProperty("data");
        Assert.Equal(1, capacity.GetProperty("windows").GetArrayLength());
        Assert.Equal(10080, capacity.GetProperty("windows")[0].GetProperty("windowMinutes").GetInt32());
        Assert.Equal("seven_day", capacity.GetProperty("windows")[0].GetProperty("id").GetString());
        Assert.Equal(new[] { 0, 0, 1, 2 }, capacity.GetProperty("history").EnumerateArray()
            .Select(point => point.GetProperty("segment").GetInt32()));
        Assert.Equal(3, capacity.GetProperty("resetCreditsAvailable").GetInt32());
        Assert.DoesNotContain("Private", capacity.GetRawText());
        Assert.DoesNotContain("codex/primary", capacity.GetRawText());
    }

    [Fact]
    public void OfficeTemperatureUsesExactOverrideOrUnambiguousOfficeAndDoesNotLeakItsIdentity()
    {
        var office = new OperationsMeasurement(10, "Private Kontor", "Temperature", "temperature", "C", 21, Now,
            Now, false, [], Now, Now, "confirmed");
        var other = office with { PointId = 12, DeviceName = "Private kitchen", Value = 31, Stale = true };
        var sources = new Dictionary<string, OperationsSourceSnapshot>
        {
            ["home"] = Source(new HomeOperationsData([office, other])),
            ["weather"] = Source(new WeatherOperationsData("Private station", [office with { Value = 1 }])),
            ["forecast"] = Source(new ForecastOperationsData(Now, Now,
                [new(Now.AddHours(6), null, 3, 0, 0, 1), new(Now.AddMinutes(30), null, 3, 0, 0, 7)]))
        };
        using var automatic = Project(sources);
        var status = automatic.RootElement.GetProperty("status");
        Assert.Equal(21, status.GetProperty("indoorTemperature").GetInt32());
        Assert.Equal(1, status.GetProperty("outdoorTemperature").GetInt32());
        Assert.Equal(7, status.GetProperty("weatherSymbol").GetInt32());
        Assert.DoesNotContain("Private", status.GetRawText());
        using var exact = Project(sources, officePointId: 12);
        Assert.Equal(31, exact.RootElement.GetProperty("status").GetProperty("indoorTemperature").GetInt32());
        Assert.Equal("stale", exact.RootElement.GetProperty("status").GetProperty("indoorFreshness").GetString());

        sources["home"] = Source(new HomeOperationsData([office, other with { DeviceName = "Another Office" }]));
        using var ambiguous = Project(sources);
        Assert.Equal(JsonValueKind.Null, ambiguous.RootElement.GetProperty("status").GetProperty("indoorTemperature").ValueKind);
        using var disappeared = Project(sources, officePointId: 99);
        Assert.Equal(JsonValueKind.Null, disappeared.RootElement.GetProperty("status").GetProperty("indoorTemperature").ValueKind);
    }

    [Fact]
    public void WeatherUsesTheNearestSupportedForecastSymbolAndDropsStaleReadings()
    {
        var forecast = new ForecastOperationsData(Now, Now,
            [new(Now.AddHours(-2), null, 3, 0, 0, 1),
             new(Now.AddMinutes(1), null, 3, 0, 0, 28),
             new(Now.AddMinutes(5), null, 3, 0, 0, 7),
             new(Now.AddMinutes(15), null, 3, 0, 0, 27)]);
        using var current = Project(new() { ["forecast"] = Source(forecast) });
        Assert.Equal(7, current.RootElement.GetProperty("status").GetProperty("weatherSymbol").GetInt32());
        using var stale = Project(new() { ["forecast"] = Source(forecast, "stale") });
        Assert.Equal(JsonValueKind.Null, stale.RootElement.GetProperty("status").GetProperty("weatherSymbol").ValueKind);
    }

    private static JsonDocument Project(Dictionary<string, OperationsSourceSnapshot> sources,
        int? officePointId = null, DateTimeOffset? now = null) =>
        JsonDocument.Parse(DeveloperDisplayProjection.ProjectOverview(new(now ?? Now, sources, []), officePointId));

    private static OperationsSourceSnapshot Source(object data, string status = "ready") =>
        new(status, status == "offline" ? "offline" : "online", status == "stale" ? "stale" : "fresh",
            Now, Now, Now, Now, data);
}
