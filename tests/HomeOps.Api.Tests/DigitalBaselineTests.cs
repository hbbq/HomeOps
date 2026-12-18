using HomeOps.Api.History.Baselines;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DigitalBaselineTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 18, 14, 17, 43, TimeSpan.Zero);

    [Fact]
    public void WeeklyReferenceTakesOverWhenSixCoveredMatchesBecomeAvailable()
    {
        var fallback = Calculate(AsOf.AddDays(-41));
        var weekly = Calculate(AsOf.AddDays(-42).AddHours(-1));

        Assert.Equal("available", fallback.Status);
        Assert.Equal("daily12w", fallback.Reference.Type);
        Assert.Equal("limited", fallback.Reference.Confidence);
        Assert.Equal(84, fallback.Reference.Possible);
        Assert.Equal(12, fallback.Alternatives!.Length);
        Assert.Equal(5, fallback.Alternatives.Count(block => block.Exclusion is null));
        Assert.Equal("available", weekly.Status);
        Assert.Equal("weekly12w", weekly.Reference.Type);
        Assert.Equal("limited", weekly.Reference.Confidence);
        Assert.Equal(6, weekly.Reference.Blocks.Count(block => block.Exclusion is null));
        Assert.Equal(84, weekly.Alternatives!.Length);
        Assert.Equal(AsOf.AddDays(-7), weekly.Reference.Blocks[0].End);
        Assert.Equal(Math.Pow(2, -7 / 28d), weekly.Reference.Blocks[0].Weight);
        Assert.Equal(0d, weekly.Reference.Blocks[0].Value);
    }

    [Fact]
    public void CoverageGapsWithinKnownHistoryCanWithholdBothReferences()
    {
        var input = Find(DigitalBaselines.Calculate(
            Snapshot(AsOf.AddDays(-84).AddHours(-24), AsOf, (_, end) =>
                end == AsOf || (AsOf - end).Days <= 40
                    ? new UsageWindow(99, 2)
                    : new UsageWindow(10, 1, "gap")), AsOf), "1h");

        Assert.Equal("insufficientHistory", input.Status);
        Assert.Equal(99d, input.Observed);
        Assert.Equal("daily12w", input.Reference.Type);
        Assert.Contains("dailySupportInsufficient", input.Reference.Reasons);
        Assert.Equal(40, input.Reference.Blocks.Count(block => block.Value is not null));
        Assert.Contains(input.Reference.Blocks, block => block is { Exclusion: "gap", Value: null });
    }

    [Fact]
    public void ACommonWatermarkBoundsTargetsAndTrendUsesTheAdjacentInterval()
    {
        var end = AsOf.AddMinutes(-3);
        var start = end.AddHours(-4);
        var previousStart = start.AddHours(-4);
        var data = Snapshot(end.AddDays(-22), end, (from, to) =>
        {
            Assert.True(to <= end);
            return (from, to) switch
            {
                var interval when interval == (start, end) => new UsageWindow(100, 4),
                var interval when interval == (previousStart, start) => new UsageWindow(90, 2),
                _ => new UsageWindow(0, 0)
            };
        });

        var inputs = DigitalBaselines.Calculate(data, AsOf);
        Assert.All(inputs, input => Assert.Equal(end, input.End));
        var rolling = Find(inputs, "4h");
        Assert.Equal(start, rolling.Start);
        Assert.Equal(new Change("previousWindow", 10), rolling.Trend);
        Assert.All(rolling.Reference.Blocks, block => Assert.True(block.End <= start));
        Assert.Equal(new Change("previousWindow", 2),
            Assert.Single(inputs, input => input is { Metric: "codex.sessions", Window: "4h" }).Trend);
    }

    [Fact]
    public void StaleTargetWithholdsAnObservedSubtotal()
    {
        var input = Find(DigitalBaselines.Calculate(
            Snapshot(AsOf.AddDays(-84), AsOf, (_, _) => new UsageWindow(500, 7, "stale")), AsOf), "1h");

        Assert.Equal("stale", input.Status);
        Assert.Null(input.Observed);
        Assert.Null(input.Trend);
        Assert.Contains("stale", input.Reference.Reasons);
    }

    [Fact]
    public void MidnightHasNoElapsedDayEvidence()
    {
        var midnight = new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero);
        var inputs = DigitalBaselines.Calculate(Snapshot(midnight.AddDays(-50), midnight), midnight);

        Assert.Equal("available", Find(inputs, "1h").Status);
        var today = Find(inputs, "today");
        Assert.Equal("missing", today.Status);
        Assert.Null(today.Observed);
        Assert.Contains("noElapsedDay", today.Reference.Reasons);
    }

    [Fact]
    public void SpringMissingHourIsExcludedFromRollingMatches()
    {
        var end = new DateTimeOffset(2026, 3, 30, 0, 30, 0, TimeSpan.Zero);
        var rolling = Find(DigitalBaselines.Calculate(Snapshot(end.AddDays(-22), end), end), "1h");

        Assert.Equal("daily12w", rolling.Reference.Type);
        Assert.Equal("clockPositionUnavailable", rolling.Reference.Blocks[0].Exclusion);
        Assert.Equal(TimeSpan.FromHours(1), rolling.Reference.Blocks[1].End - rolling.Reference.Blocks[1].Start);
    }

    [Fact]
    public void AutumnRepeatedHourMatchesByOffsetAndTodayRejectsUnequalElapsedTime()
    {
        var end = new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero);
        var inputs = DigitalBaselines.Calculate(Snapshot(end.AddDays(-22), end), end);

        var repeated = Find(inputs, "1h").Reference.Blocks[0];
        Assert.Equal(end.AddDays(-1), repeated.End);
        Assert.Equal(TimeSpan.FromHours(1), repeated.End - repeated.Start);
        Assert.Null(repeated.Exclusion);
        var today = Find(inputs, "today");
        Assert.Equal("elapsedDayMismatch", today.Reference.Blocks[0].Exclusion);
        Assert.Null(today.Trend);
    }

    [Fact]
    public void WeeklyShiftUsesCompleteSeparateCohorts()
    {
        var data = Snapshot(AsOf.AddDays(-85), AsOf, (_, end) =>
            new UsageWindow(AsOf - end <= TimeSpan.FromDays(28) ? 15 : 5, 0));
        var input = Find(DigitalBaselines.Calculate(data, AsOf), "1h");

        Assert.Equal("moderate", input.Reference.Confidence);
        Assert.Equal(new Change("recent4wVsPrior8w", 10), input.Shift);
    }

    [Fact]
    public void GitUsesTheSameWindowsWithCommitCounts()
    {
        var inputs = DigitalBaselines.Git(
            Snapshot(AsOf.AddDays(-85), AsOf, (_, _) => new UsageWindow(3, 9)), AsOf);

        Assert.Equal(new[] { "1h", "4h", "today" }, inputs.Select(input => input.Window).ToArray());
        Assert.All(inputs, input =>
        {
            Assert.Equal("git.commits", input.Metric);
            Assert.Equal("commits", input.Unit);
            Assert.Equal(3d, input.Observed);
        });
    }

    [Fact]
    public void WakaTimeConvertsMillisecondsToSecondsForTargetsAndReferences()
    {
        var inputs = DigitalBaselines.WakaTime(
            Snapshot(AsOf.AddDays(-85), AsOf, (_, _) => new UsageWindow(1250, 0)), AsOf);

        Assert.All(inputs, input =>
        {
            Assert.Equal("wakatime.seconds", input.Metric);
            Assert.Equal("seconds", input.Unit);
            Assert.Equal(1.25, input.Observed);
            Assert.All(input.Reference.Blocks, block => Assert.Equal(1.25, block.Value));
        });
    }

    private static Input Calculate(DateTimeOffset earliest) =>
        Find(DigitalBaselines.Calculate(Snapshot(earliest, AsOf), AsOf), "1h");

    private static Input Find(Input[] inputs, string window) =>
        Assert.Single(inputs, input => input.Metric == "codex.tokens" && input.Window == window);

    private static UsageSnapshot Snapshot(DateTimeOffset earliest, DateTimeOffset watermark,
        Func<DateTimeOffset, DateTimeOffset, UsageWindow>? read = null) =>
        new(earliest, watermark, "revision", [], read ?? ((_, _) => new UsageWindow(0, 0)));
}
