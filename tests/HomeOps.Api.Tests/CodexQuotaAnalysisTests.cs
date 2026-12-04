using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexQuotaAnalysisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WeeklyScenariosUseObservedRateAndRespectNextReset()
    {
        var reset = Now.AddHours(10);
        var points = Enumerable.Range(0, 10)
            .Select(i => Point(Now.AddHours(i - 9), 4 + 4 * i, reset, bank: 2)).ToArray();
        var report = CodexQuotaAnalysis.Forecast(points, [], Range(), Now);

        Assert.Equal("scenario", report.Status);
        Assert.Equal(40m, report.UsedPercent);
        Assert.Equal(2, report.AvailableBankedResets);
        Assert.Collection(report.Scenarios, row => Check(row, "slow"), row => Check(row, "typical"), row => Check(row, "fast"));

        static void Check(CodexQuotaScenario row, string name)
        {
            Assert.Equal(name, row.Name);
            Assert.Equal(4m, row.PointsPerHour);
            Assert.Equal(96m, row.PointsPerDay);
            Assert.Equal(15m, row.HoursUntilExhaustion);
            Assert.True(row.ResetBeforeExhaustion);
            Assert.Equal(50m, row.AdditionalHoursIfFullBanked);
        }
    }

    [Fact]
    public void ZeroAndMissingRateAreDifferentAndBankRequiresAWeeklyWindow()
    {
        var reset = Now.AddMinutes(80);
        var points = Enumerable.Range(0, 10)
            .Select(i => Point(Now.AddMinutes((i - 9) * 15), 60, reset, bank: 3, minutes: 300)).ToArray();
        var unchanged = CodexQuotaAnalysis.Forecast(points, [], Range(), Now);

        Assert.Equal("scenario", unchanged.Status);
        Assert.All(unchanged.Scenarios, row =>
        {
            Assert.Equal(0m, row.PointsPerHour);
            Assert.Null(row.HoursUntilExhaustion);
            Assert.True(row.ResetBeforeExhaustion);
            Assert.Null(row.AdditionalHoursIfFullBanked);
        });

        var shortHistory = CodexQuotaAnalysis.Forecast(points.TakeLast(2).ToArray(), [], Range(), Now);
        Assert.Equal("unknown", shortHistory.Status);
        Assert.Equal("insufficientRateHistory", shortHistory.Reason);
        Assert.Empty(shortHistory.Scenarios);
    }

    [Fact]
    public void ForecastRejectsStaleFallbackAndNeverSpansAnObservedReset()
    {
        var reset = Now.AddHours(24);
        var latest = Point(Now.AddMinutes(-30), 60, reset, bank: null);
        Assert.Equal("noRecentLiveSample", CodexQuotaAnalysis.Forecast([latest], [], Range(), Now).Reason);
        Assert.Equal("noRecentLiveSample", CodexQuotaAnalysis.Forecast(
            [latest with { Timestamp = Now, Source = "agentController" }], [], Range(), Now).Reason);

        var before = Enumerable.Range(0, 9)
            .Select(i => Point(Now.AddHours(i - 10), 25 + i * 5, Now.AddHours(5), bank: null)).ToArray();
        var firstNew = Point(Now.AddHours(-1), 0, reset, bank: null);
        var final = Point(Now, 6, reset, bank: null);
        var change = new CodexQuotaTransition(before[^1], firstNew, "reset", "unknown", "changedSchedule");
        Assert.Equal("insufficientRateHistory", CodexQuotaAnalysis.Forecast(
            [..before, firstNew, final], [change], Range(), Now).Reason);
    }

    [Fact]
    public void SmallProviderTimeJitterDoesNotSplitTheRateAndFullQuotaNeedsNoRate()
    {
        var reset = Now.AddHours(24);
        var sample = Enumerable.Range(0, 10).Select(i =>
            Point(Now.AddHours(i - 9), 20 + i, reset.AddSeconds(i % 2 == 0 ? 0 : 7), bank: null)).ToArray();
        var forecast = CodexQuotaAnalysis.Forecast(sample, [], Range(), Now);
        Assert.Equal("scenario", forecast.Status);
        Assert.Equal(3, forecast.RateSamples);
        Assert.All(forecast.Scenarios, row => Assert.Equal(1m, row.PointsPerHour));

        var exhausted = CodexQuotaAnalysis.Forecast([sample[^1] with { UsedPercent = 100 }], [], Range(), Now);
        Assert.Equal("exhausted", exhausted.Status);
        Assert.Empty(exhausted.Scenarios);
    }

    [Fact]
    public void EntitlementHistoryKeepsEarlyChangesWhenHundredsOfSamplesRepeat()
    {
        var points = Enumerable.Range(0, 620).Select(index =>
            Point(Now.AddMinutes(index - 620), 23, Now.AddDays(1), index < 280 ? 2 : 1) with { Balance = 0 }).ToArray();
        var history = new CodexQuotaHistory(points, [], new("observed", ["appServer"], []));
        var changes = CodexQuotaAnalysis.Entitlements(history, Range());

        Assert.Equal(new[] { 1, 1, 2 }, changes.Select(row => row.ResetCreditsAvailable!.Value));
        Assert.All(changes, row => Assert.Equal(0m, row.Balance));
        Assert.Equal(points[0].Timestamp, changes[^1].At);
    }

    private static CodexAnalyticsRange Range() => new(Now.AddDays(-1), Now.AddSeconds(1));

    private static CodexQuotaPoint Point(DateTimeOffset at, decimal used, DateTimeOffset reset, int? bank, int minutes = 10080) =>
        new(at, "appServer", "local", "codex/primary", minutes, used, reset, null, null, bank, "provider");
}
