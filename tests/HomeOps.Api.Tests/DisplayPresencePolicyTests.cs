using HomeOps.Api.Acquisition;
using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DisplayPresencePolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 20, 0, 0, TimeSpan.Zero);
    private static readonly DisplayPowerStatus On = new("ready", "on", "unknown", "unknown", false);
    private static readonly DisplayPowerStatus Off = new("ready", "off", "unknown", "unknown", true);
    private static readonly DisplayControllerStatus Owned = new("healthy", CastState: "active", Ownership: "owned");
    private static readonly DisplayControllerStatus Idle = new("paused", CastState: "idle");

    [Fact]
    public void FreshMotionRequestsOnceOnlyWhenPowerIsHeldOff()
    {
        var clock = new Clock();
        var policy = Create(clock);
        var motion = new SmartThingsMotionObservation("checking", true, clock.Now, clock.Now, clock.Now);

        var wake = policy.Observe(motion, Off, Idle);
        Assert.Equal("on", wake.Action);
        Assert.Equal(Start.AddSeconds(60), wake.Status.OffDeadline);
        Assert.Equal(Start.AddSeconds(60), wake.Status.NextTransitionAt);

        // A pre-dispatch recheck sees the same action until the command completes.
        Assert.Equal("on", policy.Observe(motion, Off, Idle).Action);
        policy.Complete("on", new("on", "cast-launch-requested"));

        Assert.Null(policy.Observe(motion, Off, Idle).Action);
        Assert.Null(policy.Observe(motion, On, Owned).Action);
        Assert.False(policy.Snapshot().RecoveryHeld);
    }

    [Fact]
    public void OnlyNewProviderTimesExtendDeadline()
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);

        clock.Now = Start.AddSeconds(20);
        var conflict = policy.Observe(Read(clock, eventAt: Start.AddSeconds(-1)), On, Owned);
        Assert.Null(conflict.Action);
        Assert.Equal(Start.AddSeconds(60), conflict.Status.OffDeadline);

        var duplicate = policy.Observe(Read(clock, eventAt: Start), On, Owned);
        Assert.Equal(Start.AddSeconds(60), duplicate.Status.OffDeadline);
        var next = policy.Observe(Read(clock, eventAt: clock.Now), On, Owned);
        Assert.Equal(Start.AddSeconds(80), next.Status.OffDeadline);
        Assert.Null(next.Action);

        clock.Now = Start.AddSeconds(61);
        Assert.Null(policy.Observe(Read(clock, active: false, eventAt: Start.AddSeconds(20)), On, Owned).Action);
        clock.Now = Start.AddSeconds(80);
        Assert.Equal("off", policy.Observe(Read(clock, active: false, eventAt: Start.AddSeconds(20)), On, Owned).Action);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unavailable")]
    [InlineData("checking")]
    [InlineData("history-unavailable")]
    public void UncertainSensorDoesNotAuthorizeOff(string status)
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(65);
        var incomplete = new SmartThingsMotionObservation(status, false, clock.Now, Start, Start);
        var decision = policy.Observe(incomplete, On, Owned);
        Assert.Null(decision.Action);
        Assert.Equal("on", decision.Status.Desired);
    }

    [Fact]
    public void DuplicateActiveNeverExtendsDeadlineOrPowersOff()
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(65);
        var unchanged = policy.Observe(Read(clock, eventAt: Start), On, Owned);
        Assert.Equal(Start.AddSeconds(60), unchanged.Status.OffDeadline);
        Assert.Equal("waiting-for-inactive", unchanged.Status.Reason);
        Assert.Null(unchanged.Action);
        Assert.False(unchanged.Status.RecoveryHeld);
    }

    [Fact]
    public void StaleSensorKeepsPreviouslyAppliedOffHold()
    {
        var clock = new Clock();
        var policy = Create(clock, stale: 20);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(60);
        var willOff = policy.Observe(Read(clock, active: false, eventAt: Start), On, Owned);
        Assert.Equal("off", willOff.Action);
        policy.Complete("off", new("off", "request-completed", true));
        var lastInactive = Read(clock, active: false, eventAt: Start);
        clock.Now = Start.AddSeconds(81);

        var stale = policy.Observe(lastInactive, On, Idle);
        Assert.Equal("stale", stale.Status.SensorStatus);
        Assert.Null(stale.Action);
        Assert.True(stale.Status.RecoveryHeld);
        Assert.Equal("off", stale.Status.Desired);
    }

    [Fact]
    public void MotionDuringOffReconcilesToSingleWakeAfterSettling()
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(60);
        Assert.Equal("off", policy.Observe(Read(clock, active: false), On, Owned).Action);

        clock.Now = clock.Now.AddSeconds(2);
        var newMotion = new SmartThingsMotionObservation("checking", true, clock.Now, clock.Now, clock.Now);
        var duringOff = policy.Observe(newMotion, On, Owned);
        Assert.Null(duringOff.Action);
        Assert.Equal("on", duringOff.Status.Desired);

        policy.Complete("off", new("off", "rpc-timeout", true));
        Assert.Equal("on", policy.Observe(newMotion, Off, Owned).Action);
        policy.Complete("on", new("on", "cast-launch-requested"));
        Assert.Null(policy.Observe(newMotion, On, Owned).Action);
    }

    [Fact]
    public void SupersededNonSubmittedOffCanBeReconsideredAfterFreshEvidence()
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(60);
        Assert.Equal("off", policy.Observe(Read(clock, active: false), On, Owned).Action);
        policy.Complete("off", new("off", "presence-changed", false));
        Assert.Equal("off", policy.Observe(Read(clock, active: false), On, Owned).Action);
    }

    [Fact]
    public void FailureAfterPossibleSubmissionOrAuthFailureNeverReplaysAssistant()
    {
        var clock = new Clock();
        var policy = Create(clock);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(65);
        Assert.Equal("off", policy.Observe(Read(clock, active: false), On, Owned).Action);
        policy.Complete("off", new("off", "reauthorization-required", false));
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Null(policy.Observe(Read(clock, active: false), On, Owned).Action);

        Assert.True(policy.SetHeld(true));
        Assert.True(policy.SetHeld(false));
        Assert.Equal("off", policy.Observe(Read(clock, active: false), On, Owned).Action);
        policy.Complete("off", new("off", "rpc-timeout", true));
        Assert.Null(policy.Observe(Read(clock, active: false), On, Owned).Action);
        Assert.True(policy.Snapshot().RecoveryHeld);
    }

    [Fact]
    public void TemporaryNonSubmissionHasBoundedRetry()
    {
        var clock = new Clock();
        var policy = Create(clock, mode: "always-off");
        for (var index = 0; index < 3; index++)
        {
            Assert.Equal("off", policy.Observe(new("missing"), On, Owned).Action);
            policy.Complete("off", new("off", "power-command-in-progress", false));
            var deferred = policy.Observe(new("missing"), On, Owned);
            Assert.Null(deferred.Action);
            if (index < 2)
                Assert.Equal(clock.Now.AddSeconds(10), deferred.Status.NextTransitionAt);
            clock.Now = clock.Now.AddSeconds(10);
        }

        Assert.Null(policy.Observe(new("missing"), On, Owned).Action);
    }

    [Fact]
    public void HoldModesAndUnavailableOwnershipProtectOtherSessions()
    {
        var clock = new Clock();
        var policy = Create(clock);
        Assert.True(policy.ChangeMode("always-off"));
        var unrelated = new DisplayControllerStatus("foreign", CastState: "active", Ownership: "unknown");
        Assert.Null(policy.Observe(new("missing"), On, unrelated).Action);
        Assert.True(policy.Snapshot().RecoveryHeld);
        Assert.Null(policy.Observe(new("missing"), On, Idle).Action);

        Assert.True(policy.SetHeld(true));
        Assert.Equal("held", policy.Observe(new("missing"), On, Owned).Status.State);
        Assert.Null(policy.Observe(new("missing"), On, Owned).Action);
        Assert.True(policy.SetHeld(false));
        Assert.Equal("off", policy.Observe(new("missing"), On, Owned).Action);

        Assert.True(policy.ChangeMode("always-on"));
        Assert.Null(policy.Observe(new("missing"), Off, unrelated).Action);
        Assert.Equal("on", policy.Observe(new("missing"), Off, Idle).Action);
        Assert.Null(policy.Observe(new("missing"), On, Owned).Action);
    }

    [Fact]
    public void RestartPreservesMotionDeadlineAndControlOverrides()
    {
        var clock = new Clock();
        var store = new Store();
        var policy = Create(clock, store);
        policy.Observe(Read(clock, eventAt: Start), On, Owned);
        Assert.True(policy.SetHeld(true));
        Assert.True(policy.ChangeMode("always-off"));

        clock.Now = Start.AddSeconds(10);
        var restored = Create(clock, store).Observe(new("missing"), On, Owned);
        Assert.True(restored.Status.Held);
        Assert.Equal("always-off", restored.Status.Mode);
        Assert.Equal(Start, restored.Status.LastMotionAt);
        Assert.Equal(Start.AddSeconds(60), restored.Status.OffDeadline);
        Assert.Null(restored.Action);
    }

    [Fact]
    public void DeadlineIsRecomputedFromSameProviderTimeAfterConfigurationChanges()
    {
        var clock = new Clock();
        var store = new Store();
        Create(clock, store).Observe(Read(clock, eventAt: Start), On, Owned);
        clock.Now = Start.AddSeconds(100);
        var restored = Create(clock, store, offDelay: 1800);
        var decision = restored.Observe(Read(clock, active: false, eventAt: Start), On, Owned);

        Assert.Null(decision.Action);
        Assert.Equal(Start, decision.Status.LastMotionAt);
        Assert.Equal(Start.AddMinutes(30), decision.Status.OffDeadline);
        Assert.Equal(Start.AddMinutes(30), store.Load()?.OffDeadline);
    }

    [Fact]
    public void ManualHoldPersistsWithoutMotion()
    {
        var clock = new Clock();
        var store = new Store();
        var policy = Create(clock, store);
        Assert.True(policy.SetHeld(true));
        Assert.True(Create(clock, store).Snapshot().Held);
    }

    [Fact]
    public void StoreFailureSuppressesTransitionsAndCanRecover()
    {
        var clock = new Clock();
        var store = new Store { Writable = false };
        var policy = Create(clock, store);
        var failed = policy.Observe(Read(clock, eventAt: Start), Off, Idle);
        Assert.Null(failed.Action);
        Assert.True(failed.Status.RecoveryHeld);
        Assert.Equal("presence-store-unavailable", failed.Status.Reason);

        store.Writable = true;
        clock.Now = Start.AddSeconds(11);
        Assert.Equal("on", policy.Observe(Read(clock, eventAt: Start), Off, Idle).Action);
    }

    [Fact]
    public void FileStoreBindsStateToSensorScopeAndRejectsOversizeRecord()
    {
        var directory = Directory.CreateTempSubdirectory("homeops-display-presence-");
        try
        {
            var store = new DisplayPresenceStore(directory.FullName, "display/motion-1", NullLogger.Instance);
            var expected = new DisplayPresenceRecord("auto", true, Start, Start.AddSeconds(60), 60, "on");
            Assert.True(store.TrySave(expected));
            Assert.Equal(expected, store.Load());
            Assert.Null(new DisplayPresenceStore(directory.FullName, "display/motion-2", NullLogger.Instance).Load());

            using (var stream = File.OpenWrite(Path.Combine(directory.FullName, "presence.v1.json")))
                stream.SetLength(2049);
            Assert.Null(store.Load());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static SmartThingsMotionObservation Read(Clock clock, bool active = true, DateTimeOffset? eventAt = null) =>
        new("fresh", active, clock.Now, eventAt, eventAt is null ? null : clock.Now);

    private static DisplayPresencePolicy Create(Clock clock, Store? store = null, int offDelay = 60,
        int stale = 120, string mode = "auto") => new(new()
    {
        Enabled = true,
        OffDelaySeconds = offDelay,
        SensorStaleAfterSeconds = stale,
        Mode = mode
    }, store ?? new(), clock, NullLogger.Instance);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Store : IDisplayPresenceStore
    {
        private DisplayPresenceRecord? _record;
        public bool Writable { get; set; } = true;
        public DisplayPresenceRecord? Load() => _record;
        public bool TrySave(DisplayPresenceRecord state)
        {
            if (!Writable)
                return false;
            _record = state;
            return true;
        }
    }
}
