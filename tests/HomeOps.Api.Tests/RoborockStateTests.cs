using HomeOps.Api.History;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class RoborockStateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 12, 50, 0, TimeSpan.Zero);

    [Fact]
    public void LocalMapRetriesStayShortAndDoNotInflateCloudBackoff()
    {
        var retries = new RoborockMapRetries();
        foreach (var seconds in new[] { 5, 10, 20, 30, 30, 30 })
            Assert.Equal(TimeSpan.FromSeconds(seconds), retries.ReferenceFailed(5));

        Assert.Equal(120d, retries.CloudFailed(TimeSpan.FromSeconds(15)));
        Assert.Equal(TimeSpan.FromSeconds(5), retries.ReferenceFailed(5));
        Assert.Equal(TimeSpan.FromSeconds(90), retries.ReferenceFailed(5, 90));
        Assert.Equal(240d, retries.CloudFailed(TimeSpan.FromSeconds(15)));

        retries.Reset();
        Assert.Equal(TimeSpan.FromSeconds(5), retries.ReferenceFailed(5));
        Assert.Equal(180d, retries.CloudFailed(TimeSpan.FromSeconds(90)));
    }

    [Theory]
    [InlineData(5, 0)]
    [InlineData(11, 1)]
    [InlineData(17, 2)]
    [InlineData(18, 3)]
    public void CleaningModesUseLiveCountersAndKnownSuction(int stateCode, int inCleaning)
    {
        var state = new RoborockState();

        var telemetry = state.Observe(Status(stateCode, 21, 0.275, inCleaning), Start);

        Assert.Equal("cleaning", telemetry.State);
        Assert.Equal(92, telemetry.BatteryPercent);
        Assert.Equal(21, telemetry.CleaningSeconds);
        Assert.Equal(0.275, telemetry.CleanedAreaM2);
        Assert.Equal("Standard", telemetry.SuctionMode);
        Assert.Null(telemetry.ErrorCode);
        Assert.Null(telemetry.Error);
        Assert.Equal(Start, telemetry.ObservedAt);
        Assert.Equal(1, state.RunGeneration);
    }

    [Fact]
    public void PausedAndReturningSamplesKeepTheLastAcceptedPair()
    {
        var state = new RoborockState();
        state.Observe(Status(5, 390, 7.62, 1), Start);

        var paused = state.Observe(Status(10, 390, 7.62, 1), Start.AddSeconds(5));
        var regressed = state.Observe(Status(5, 7, 0, 1), Start.AddSeconds(10));
        var returning = state.Observe(Status(6, 394, 0, 0), Start.AddSeconds(15));
        var docking = state.Observe(Status(15, 394, 7.62, 0), Start.AddSeconds(20));

        Assert.Equal("paused", paused.State);
        Assert.Equal(390, paused.CleaningSeconds);
        Assert.Equal(390, regressed.CleaningSeconds);
        Assert.Equal(7.62, regressed.CleanedAreaM2);
        Assert.Equal("returning", returning.State);
        Assert.Equal(390, returning.CleaningSeconds);
        Assert.Equal(7.62, returning.CleanedAreaM2);
        Assert.Equal("returning", docking.State);
        Assert.Equal(394, docking.CleaningSeconds);
        Assert.Equal(7.62, docking.CleanedAreaM2);
        Assert.Equal(1, state.RunGeneration);
    }

    [Theory]
    [InlineData(2, "idle")]
    [InlineData(3, "idle")]
    [InlineData(8, "charging")]
    [InlineData(100, "charging")]
    public void InactiveStatusClearsTheRunEvenWhenFirmwareRetainsItsCounters(int stateCode, string expectedState)
    {
        var state = new RoborockState();
        state.Observe(Status(5, 394, 7.62, 1), Start);
        state.Observe(Status(6, 394, 7.62, 0), Start.AddSeconds(5));

        var inactive = state.Observe(Status(stateCode, 394, 7.62, 0), Start.AddSeconds(10));
        var idlePause = state.Observe(Status(10, 394, 7.62, 0), Start.AddSeconds(15));
        var newRun = state.Observe(Status(5, 0, 0, 1), Start.AddSeconds(20));

        Assert.Equal(expectedState, inactive.State);
        Assert.Null(inactive.CleaningSeconds);
        Assert.Null(inactive.CleanedAreaM2);
        Assert.Equal("idle", idlePause.State);
        Assert.Null(idlePause.CleaningSeconds);
        Assert.Equal(0, newRun.CleaningSeconds);
        Assert.Equal(0d, newRun.CleanedAreaM2);
        Assert.Equal(2, state.RunGeneration);
    }

    [Theory]
    [InlineData(7.62)]
    [InlineData(0d)]
    public void ReturningToCleaningWithResetCountersStartsANewRun(double previousArea)
    {
        var state = new RoborockState();
        state.Observe(Status(5, 394, previousArea, 1), Start);
        state.Observe(Status(6, 394, previousArea, 0), Start.AddSeconds(5));

        var restarted = state.Observe(Status(5, 1, 0, 1), Start.AddSeconds(10));

        Assert.Equal(1, restarted.CleaningSeconds);
        Assert.Equal(0d, restarted.CleanedAreaM2);
        Assert.Equal(2, state.RunGeneration);
        Assert.True(state.RunRestarted);
        state.Observe(Status(5, 6, 0.1, 1), Start.AddSeconds(15));
        Assert.False(state.RunRestarted);
    }

    [Theory]
    [InlineData(1, 0d, true)]
    [InlineData(7, 0d, true)]
    [InlineData(13, 0d, false)]
    [InlineData(1, 0.1, false)]
    public void CleaningFlagRestartRequiresStartupCounters(int seconds, double area, bool restarted)
    {
        var state = new RoborockState();
        state.Observe(Status(5, 21, 0.275, 1), Start);
        state.Observe(Status(5, 21, 0.275, 0), Start.AddSeconds(5));

        var cleaning = state.Observe(Status(5, seconds, area, 1), Start.AddSeconds(10));

        Assert.Equal(restarted ? seconds : 21, cleaning.CleaningSeconds);
        Assert.Equal(restarted ? area : 0.275, cleaning.CleanedAreaM2);
        Assert.Equal(restarted ? 2 : 1, state.RunGeneration);
    }

    [Fact]
    public void ReturningWithoutRunEvidenceStartsAMapGenerationWithoutPreviousCounters()
    {
        var state = new RoborockState();

        var returning = state.Observe(Status(6, 427, 5.33, 0), Start);

        Assert.Equal("returning", returning.State);
        Assert.Null(returning.CleaningSeconds);
        Assert.Null(returning.CleanedAreaM2);
        Assert.Equal(1, state.RunGeneration);
        state.Observe(Status(15, 427, 5.33, 0), Start.AddSeconds(15));
        Assert.Equal(1, state.RunGeneration);

        state.Observe(Status(8, 427, 5.33, 0), Start.AddSeconds(30));
        state.Observe(Status(6, 427, 5.33, 0), Start.AddSeconds(45));
        Assert.Equal(2, state.RunGeneration);
    }

    [Fact]
    public void ALongObservationGapExpiresRunContinuity()
    {
        var state = new RoborockState();
        state.Observe(Status(5, 394, 7.62, 1), Start);
        state.Observe(Status(99, 394, 7.62, 1), Start.AddMinutes(1));

        var returning = state.Observe(Status(6, 0, 0, 0), Start.AddMinutes(3));
        var returnGeneration = state.RunGeneration;
        var newRun = state.Observe(Status(5, 13, 0.1725, 1), Start.AddMinutes(3).AddSeconds(5));

        Assert.Null(returning.CleaningSeconds);
        Assert.Equal(13, newRun.CleaningSeconds);
        Assert.Equal(0.1725, newRun.CleanedAreaM2);
        Assert.Equal(2, returnGeneration);
        Assert.Equal(3, state.RunGeneration);
    }

    [Fact]
    public void ErrorLabelsUseOnlyKnownCodesOrFixedFallbackText()
    {
        var state = new RoborockState();
        state.Observe(Status(5, 21, 0.275, 1), Start);

        var known = state.Observe(Status(12, 0, 0, 0, 8), Start.AddSeconds(5));
        var unknown = state.Observe(Status(12, 0, 0, 0, 987), Start.AddSeconds(10));
        var chargingFault = state.Observe(Status(9, 21, 0.275, 0, null), Start.AddSeconds(15));

        Assert.Equal("error", known.State);
        Assert.Equal(8, known.ErrorCode);
        Assert.Equal("Vacuum stuck", known.Error);
        Assert.Equal(21, known.CleaningSeconds);
        Assert.Equal(987, unknown.ErrorCode);
        Assert.Equal("Vacuum error", unknown.Error);
        Assert.Equal("error", chargingFault.State);
        Assert.Null(chargingFault.ErrorCode);
        Assert.Null(chargingFault.CleaningSeconds);
    }

    [Fact]
    public void UnknownStateAndSuctionDoNotImplyACleaningRun()
    {
        var state = new RoborockState();

        var unknown = state.Observe(Status(999, 427, 5.33, 1) with { FanPowerCode = 999 }, Start);

        Assert.Equal("unknown", unknown.State);
        Assert.Null(unknown.SuctionMode);
        Assert.Null(unknown.CleaningSeconds);
        Assert.Null(unknown.CleanedAreaM2);
        Assert.Equal(0, state.RunGeneration);
    }

    [Fact]
    public void HistoryDistinguishesAStandaloneReturnAndARechargeFromTheEndOfACleaningRun()
    {
        var state = new RoborockState();

        Assert.Equal("unknown", Observe(Status(6, 420, 6, 0), 0).State);
        Assert.Equal("cleaning", Observe(Status(5, 0, 0, 1), 5).State);
        Assert.Equal("unknown", Observe(Status(8, 420, 6, 1), 10).State);
        Assert.Equal("cleaning", Observe(Status(5, 421, 6, 1), 15).State);
        var returning = Observe(Status(6, 422, 6.1, 0), 20);
        Assert.Equal("returning", returning.State);
        Assert.Equal(422d, returning.DurationSeconds);
        Assert.Equal(6.1, returning.AreaM2);
        Assert.Equal("docked", Observe(Status(8, 422, 6.1, 0), 25).State);

        ActivitySample Observe(RoborockStatus status, int seconds) =>
            RoborockHistory.Observe(status, state.Observe(status, Start.AddSeconds(seconds)), state.RunRestarted);
    }

    [Theory]
    [InlineData(true, "completed")]
    [InlineData(false, "interrupted")]
    public void HistoryUsesExactRecordTimesAndCounters(bool completed, string outcome)
    {
        var finishedAt = Start.AddMinutes(12);
        var record = new RoborockCleaningRecord(Start.ToUnixTimeSeconds(), finishedAt.ToUnixTimeSeconds(),
            420, 6.14, completed);

        Assert.Null(record.ToSample(finishedAt.AddSeconds(-1)));
        Assert.Null((record with { AreaM2 = double.NaN }).ToSample(finishedAt));
        var sample = Assert.IsType<ActivitySample>(record.ToSample(finishedAt.AddSeconds(5)));
        Assert.Equal(outcome, sample.State);
        Assert.Equal(Start, sample.StartedAt);
        Assert.Equal(finishedAt, sample.FinishedAt);
        Assert.Equal(420d, sample.DurationSeconds);
        Assert.Equal(6.14, sample.AreaM2);
    }

    [Fact]
    public void LocalZonesOverrideRoomIdsAndAlsoWorkWithoutSegmentation()
    {
        var options = new RoborockOptions
        {
            RoomNames = { [16] = "Hall" },
            RoomZones = [new("Kök", 820, -890, 100, 120)]
        };
        var map = new RoborockMapGeometry(new(700, -1300, 414, 732), new(820, -890), 16, null, null);
        Assert.Equal("Kök", options.LabelRoom(map)?.RoomLabel);
        Assert.Equal("Kök", options.LabelRoom(map with { RoomId = null })?.RoomLabel);
        var outside = map with { Robot = new(920, -890) };
        Assert.Equal("Hall", options.LabelRoom(outside)?.RoomLabel);
        Assert.Equal("Room 17", options.LabelRoom(outside with { RoomId = 17 })?.RoomLabel);
        Assert.Null(options.LabelRoom(outside with { RoomId = null })?.RoomLabel);
        Assert.Null(options.LabelRoom(null));
    }

    private static RoborockStatus Status(int code, int seconds, double area, int inCleaning, int? errorCode = 0)
        => new(code, 92, seconds, area, 102, inCleaning, errorCode, "untrusted upstream text");
}
