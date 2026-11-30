using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ClaudeCapacityHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(15);

    [Fact]
    public void ResetJitterContinuesOnlyTheMatchingWindow()
    {
        var history = new ClaudeCapacityHistory();
        var shortReset = Now.AddHours(2);
        var weeklyReset = Now.AddDays(3);
        var later = Now.AddMinutes(15);
        var final = later.AddMinutes(15);

        Record(history, Now, Short(40, shortReset), Week(10, weeklyReset));
        Record(history, later, Short(43, shortReset.AddMilliseconds(75)), Week(13, weeklyReset));
        Record(history, final, Short(44, shortReset.AddMinutes(2)), Week(15, weeklyReset));

        var points = history.Project(final, 30);
        var shortPoints = points.Where(point => point.WindowId == "five_hour").ToArray();
        var weeklyPoints = points.Where(point => point.WindowId == "seven_day").ToArray();
        Assert.Equal(new[] { 0, 0, 1 }, shortPoints.Select(point => point.Segment));
        Assert.All(weeklyPoints, point => Assert.Equal(0, point.Segment));
        Assert.Equal(3, weeklyPoints.Length);
        Assert.Equal(shortReset.AddHours(-5), shortPoints[0].NominalStartAt);
        Assert.Equal(shortReset.AddMilliseconds(75), shortPoints[1].ResetsAt);
        Assert.Equal(weeklyReset.AddDays(-7), weeklyPoints[0].NominalStartAt);
    }

    [Fact]
    public void MissingWindowAndMissedPollBreakTheLineAcrossRestarts()
    {
        var path = Path.GetTempFileName();
        try
        {
            var history = new ClaudeCapacityHistory();
            var shortReset = Now.AddHours(2);
            var weeklyReset = Now.AddDays(3);
            Record(history, Now, Short(15, shortReset), Week(5, weeklyReset));
            Record(history, Now + Poll, Short(null, null, "unavailable"), Week(6, weeklyReset));
            history.Save(path);

            var restarted = new ClaudeCapacityHistory();
            restarted.Load(path, Now + Poll, 30);
            Record(restarted, Now.AddMinutes(30), Short(18, shortReset), Week(8, weeklyReset));
            Record(restarted, Now.AddHours(1), Short(20, shortReset), Week(9, weeklyReset));

            var points = restarted.Project(Now.AddHours(1), 30);
            Assert.Equal(new[] { 0, 1, 2 }, points.Where(point => point.WindowId == "five_hour").Select(point => point.Segment));
            Assert.Equal(new[] { 0, 0, 0, 1 }, points.Where(point => point.WindowId == "seven_day").Select(point => point.Segment));
            Assert.DoesNotContain(points, point => point.WindowId == "five_hour" && point.Timestamp == Now + Poll);
            Assert.DoesNotContain("test label", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AReportedZeroAndARefillArePreservedWithoutInventingAStart()
    {
        var history = new ClaudeCapacityHistory();
        var reset = Now.AddHours(3);
        Record(history, Now, Short(0, null, "reported"));
        Record(history, Now + Poll, Short(50, reset));
        Record(history, Now.AddMinutes(30), Short(30, reset));
        Record(history, Now.AddMinutes(45), Short(31, reset));

        var points = history.Project(Now.AddMinutes(45), 30);
        Assert.Equal(new decimal[] { 0, 50, 30, 31 }, points.Select(point => point.UsedPercent));
        Assert.Equal(new[] { 0, 1, 2, 2 }, points.Select(point => point.Segment));
        Assert.Null(points[0].ResetsAt);
        Assert.Null(points[0].NominalStartAt);
        Assert.Equal(reset.AddHours(-5), points[1].NominalStartAt);
    }

    [Fact]
    public void PercentagesWithoutAConfirmedDurationCannotSupplyAnEvenPaceStart()
    {
        var history = new ClaudeCapacityHistory();
        var approvedScoped = new ClaudeCapacityWindow("seven_day_fable", "test label", 12, 88, null, Now.AddDays(2), "active");
        Record(history, Now, approvedScoped, Short(20, Now.AddHours(12)), Week(5, Now, "expired"));

        var points = history.Project(Now, 30);
        Assert.Equal(2, points.Count);
        Assert.All(points, point => Assert.Null(point.NominalStartAt));
        Assert.DoesNotContain(points, point => point.WindowId == "seven_day");
    }

    [Fact]
    public void StartupPruneRewritesOldCheckpointEvenWithoutAFreshSample()
    {
        var path = Path.GetTempFileName();
        try
        {
            var history = new ClaudeCapacityHistory();
            Record(history, Now, Short(40, Now.AddHours(2)));
            history.Save(path);

            var later = Now.AddDays(2);
            var restarted = new ClaudeCapacityHistory();
            restarted.Load(path, later, 1);
            Assert.True(restarted.Prune(later, 1));
            Assert.Empty(restarted.Project(later, 1));
            Assert.False(restarted.Prune(later, 1));
            restarted.Save(path);

            var reloaded = new ClaudeCapacityHistory();
            reloaded.Load(path, later, 1);
            Assert.False(reloaded.Prune(later, 1));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void UnapprovedCheckpointIdentifiersCannotReachTheProjection()
    {
        var path = Path.GetTempFileName();
        try
        {
            var history = new ClaudeCapacityHistory();
            Record(history, Now, Short(40, Now.AddHours(2)));
            history.Save(path);
            File.WriteAllText(path, File.ReadAllText(path).Replace("five_hour", "seven_day_private_label", StringComparison.Ordinal));

            var restarted = new ClaudeCapacityHistory();
            restarted.Load(path, Now, 30);
            Assert.Empty(restarted.Project(Now, 30));
            Assert.True(restarted.Prune(Now, 30));
            restarted.Save(path);
            Assert.DoesNotContain("private_label", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void OneActualSamplePerQuarterHourCoversTheEntireWeeklyWindow()
    {
        var history = new ClaudeCapacityHistory();
        var reset = Now.AddDays(7);
        for (var index = 0; index < 672; index++)
        {
            var time = Now.AddMinutes(index * 15);
            Record(history, time, Week(index / 10, reset));
        }

        var points = history.Project(reset, 30);
        Assert.Equal(672, points.Count);
        Assert.All(points, point => Assert.Equal(0, point.Segment));
        Assert.Equal(Now, points.First().Timestamp);
        Assert.Equal(reset - Poll, points.Last().Timestamp);
        Assert.False(history.Record(new(Now, [Week(75, reset)], null), reset, 30, Poll));
        Assert.False(history.Record(new(reset.AddMinutes(1), [Week(10, reset.AddDays(7))], null), reset, 30, Poll));
    }

    private static void Record(ClaudeCapacityHistory history, DateTimeOffset received, params ClaudeCapacityWindow[] windows) =>
        Assert.True(history.Record(new(received, windows, null), received, 30, Poll));

    private static ClaudeCapacityWindow Short(decimal? used, DateTimeOffset? reset, string status = "active") =>
        new("five_hour", "test label", used, used is null ? null : 100 - used, 300, reset, status);

    private static ClaudeCapacityWindow Week(decimal used, DateTimeOffset reset, string status = "active") =>
        new("seven_day", "test label", used, 100 - used, 10_080, reset, status);
}
