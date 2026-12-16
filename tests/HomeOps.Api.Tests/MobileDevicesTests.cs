using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class MobileDevicesTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);

    [Fact]
    public void PrinterPublishesProgressAndEtaThenRecordsOneMatchingCompletion()
    {
        var devices = new MobileDevices();
        var finish = Start.AddMinutes(2);
        var estimates = new U1Estimates(
            ModelProgress: new(.46, "model", "m73FileCheckpoint", "provisional", Start),
            CompletionTime: new(finish, "job", "m73FileCheckpoint", "provisional", Start));
        var printing = Printer("printing", Start) with { Estimates = estimates };

        var condition = Assert.Single(Observe(devices, printing));
        Assert.Equal("condition", condition.Kind);
        Assert.Equal("snapmaker:u1", condition.Id);
        Assert.Equal("Snapmaker U1", condition.Source);
        Assert.Equal(46, condition.Progress);
        Assert.Equal(finish, condition.Eta);
        Assert.Equal(Start + StaleAfter, condition.FreshUntil);
        Assert.Empty(Observe(devices, printing));

        var terminal = Start.AddSeconds(5);
        var completed = Printer("completed", terminal) with { TerminalAt = terminal };
        Assert.Collection(Observe(devices, completed),
            resolve => Assert.Equal("resolve", resolve.Kind),
            completion =>
            {
                Assert.Equal("event", completion.Kind);
                Assert.Equal("Snapmaker U1", completion.Source);
                Assert.Contains("hinge.gcode", completion.Body);
                Assert.Equal(terminal, completion.Timestamp);
            });
        Assert.Empty(Observe(devices, completed with { ObservedAt = terminal.AddSeconds(5) }));
        Assert.Empty(Observe(devices, printing));
    }

    [Fact]
    public void PrinterStartupAndCancelledOrDifferentRunsResolveWithoutCompletion()
    {
        var devices = new MobileDevices();
        var completed = Printer("completed", Start) with { TerminalAt = Start };
        Assert.Equal("resolve", Assert.Single(Observe(devices, completed)).Kind);
        Assert.Single(Observe(devices, Printer("printing", Start.AddSeconds(5))));
        Assert.Equal("resolve", Assert.Single(Observe(devices, Printer("cancelled", Start.AddSeconds(10)))).Kind);
        Assert.Single(Observe(devices, Printer("printing", Start.AddSeconds(15))));
        var otherFinished = Start.AddSeconds(20);
        Assert.Equal("resolve", Assert.Single(Observe(devices,
            Printer("completed", otherFinished) with { RunId = "other", TerminalAt = otherFinished })).Kind);
    }

    [Fact]
    public void OfflineStaleAndUnknownSamplesDoNotResolvePrinterCondition()
    {
        var devices = new MobileDevices();
        Assert.Single(Observe(devices, Printer("printing", Start)));
        var later = Start.AddSeconds(5);
        var idle = Snapshot(Printer("idle", later), later);
        Assert.Empty(devices.Observe(U1OperationsSource.SourceKey, idle with
        {
            Status = "offline", Availability = "offline"
        }, later, StaleAfter));
        Assert.Empty(devices.Observe(U1OperationsSource.SourceKey, idle with { LastSuccessAt = null }, later, StaleAfter));
        Assert.Empty(devices.Observe(U1OperationsSource.SourceKey, idle, later + StaleAfter, StaleAfter));
        Assert.Empty(Observe(devices, Printer("unknown", later) with { RunId = null }));
        Assert.Equal("resolve", Assert.Single(Observe(devices, Printer("idle", later.AddSeconds(5)))).Kind);
    }

    [Fact]
    public void VacuumPublishesCleaningAndReturningThenOneCompletionAtDock()
    {
        var devices = new MobileDevices();
        var cleaning = Assert.Single(Observe(devices, Vacuum("cleaning", Start) with { CleaningFinished = false }));
        Assert.Equal("condition", cleaning.Kind);
        Assert.Equal("roborock:s5", cleaning.Id);
        Assert.Equal("Roborock S5", cleaning.Source);
        Assert.Contains("12.5", cleaning.Body);
        Assert.Null(cleaning.Progress);
        Assert.Null(cleaning.Eta);

        var returning = Vacuum("returning", Start.AddSeconds(5));
        Assert.Contains("Returning to dock", Assert.Single(Observe(devices, returning)).Title);
        Assert.Empty(Observe(devices, returning));
        var docked = Vacuum("charging", Start.AddSeconds(10));
        Assert.Collection(Observe(devices, docked),
            resolve => Assert.Equal("resolve", resolve.Kind),
            completion =>
            {
                Assert.Equal("event", completion.Kind);
                Assert.Equal("Roborock S5", completion.Source);
                Assert.Contains("before docking", completion.Body);
            });
        Assert.Empty(Observe(devices, docked with { ObservedAt = Start.AddSeconds(15) }));
    }

    [Theory]
    [InlineData(true, false, 5)]
    [InlineData(false, true, 5)]
    [InlineData(null, true, 5)]
    [InlineData(true, true, 20)]
    public void VacuumDoesNotReportCompletionOnRechargeOrAcrossObservationGaps(
        bool? returningFinished, bool? chargingFinished, int gapSeconds)
    {
        var devices = new MobileDevices();
        Assert.Single(Observe(devices, Vacuum("cleaning", Start)));
        var later = Start.AddSeconds(5);
        Assert.Single(Observe(devices, Vacuum("returning", later) with { CleaningFinished = returningFinished }));
        var docked = Vacuum("charging", later.AddSeconds(gapSeconds)) with { CleaningFinished = chargingFinished };
        Assert.Equal("resolve", Assert.Single(Observe(devices, docked)).Kind);
    }

    [Fact]
    public void VacuumDoesNotReportCompletionOnStartupOrAStandaloneReturn()
    {
        var devices = new MobileDevices();
        Assert.Equal("resolve", Assert.Single(Observe(devices, Vacuum("charging", Start))).Kind);
        var returning = Vacuum("returning", Start.AddSeconds(5)) with { CleaningSeconds = null, CleanedAreaM2 = null };
        Assert.Empty(Observe(devices, returning));
        Assert.Equal("resolve", Assert.Single(Observe(devices, Vacuum("charging", Start.AddSeconds(10)))).Kind);
        Assert.Single(Observe(devices, Vacuum("cleaning", Start.AddSeconds(15))));
        Assert.Equal("resolve", Assert.Single(Observe(devices, Vacuum("idle", Start.AddSeconds(20)))).Kind);
    }

    private static U1Telemetry Printer(string state, DateTimeOffset time) =>
        new(state, "run", "hinge.gcode", time, null, null, null, null, null, null, null,
            [], new(null, null), [], null, new());

    private static RoborockTelemetry Vacuum(string state, DateTimeOffset time) =>
        new(state, 83, 480, 12.5, "Standard", null, null, time) { CleaningFinished = true };

    private static IEnumerable<MobilePost> Observe(MobileDevices devices, U1Telemetry printer) =>
        devices.Observe(U1OperationsSource.SourceKey, Snapshot(printer, printer.ObservedAt),
            printer.ObservedAt, StaleAfter);

    private static IEnumerable<MobilePost> Observe(MobileDevices devices, RoborockTelemetry vacuum) =>
        devices.Observe(RoborockOperationsSource.SourceKey, Snapshot(vacuum, vacuum.ObservedAt),
            vacuum.ObservedAt, StaleAfter);

    private static OperationsSourceSnapshot Snapshot(object data, DateTimeOffset observedAt) =>
        new("ready", "online", "fresh", observedAt, observedAt, observedAt, null, data);
}
