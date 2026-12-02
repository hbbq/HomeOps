using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class PhysicalDisplayPowerTests
{
    [Fact]
    public async Task OffHoldsRecoveryAndPersistsIntentBeforeCommit()
    {
        var fixture = new Fixture();
        fixture.Provider.BeforeCommit = () => Assert.True(fixture.Power.HoldsRecovery);
        fixture.Provider.AfterCommit = () => Assert.Equal("off", fixture.Store.Desired);

        var result = await fixture.Run("off", Owned);
        Assert.Equal("request-completed", result.Outcome);
        Assert.True(result.Submitted);
        Assert.True(fixture.Power.HoldsRecovery);

        var power = new PhysicalDisplayPower("ready", fixture.Store, fixture.Provider, fixture.Clock, NullLogger.Instance);
        Assert.True(power.HoldsRecovery);
        Assert.Equal("unknown", power.Snapshot().Actual);
    }

    [Fact]
    public async Task OwnershipChangeAfterAuthenticationAbortsWithoutSubmission()
    {
        var fixture = new Fixture();
        var reads = 0;
        var result = await fixture.Run("off", () => ++reads == 1 ? Owned() : new("owned", "other-session"));
        Assert.Equal("ownership-changed", result.Outcome);
        Assert.False(result.Submitted);
        Assert.Equal("on", fixture.Store.Desired);
        Assert.False(fixture.Power.HoldsRecovery);
        Assert.Equal(0, fixture.Provider.Submissions);
    }

    [Fact]
    public async Task SupersededAutomaticOffDoesNotSubmitOrLeaveAnOffHold()
    {
        var fixture = new Fixture();
        var reads = 0;
        var result = await fixture.Run("off", () => ++reads == 1
            ? Owned()
            : new("blocked", Reason: "presence-changed"));

        Assert.Equal("presence-changed", result.Outcome);
        Assert.False(result.Submitted);
        Assert.Equal(0, fixture.Provider.Submissions);
        Assert.Equal("on", fixture.Store.Desired);
        Assert.False(fixture.Power.HoldsRecovery);
    }

    [Fact]
    public async Task UnrelatedOrIdleReceiverNeverInvokesAssistant()
    {
        var fixture = new Fixture();
        foreach (var target in new DisplayPowerTarget[] { new("blocked", Reason: "unrelated-cast-session"), new("idle") })
        {
            var result = await fixture.Run("off", () => target);
            Assert.False(result.Submitted);
        }

        Assert.Equal(0, fixture.Provider.Attempts);
        Assert.False(fixture.Power.HoldsRecovery);
    }

    [Fact]
    public async Task RejectedGrantLeavesExistingIntentAndCooldownDoesNotResubmit()
    {
        var fixture = new Fixture();
        fixture.Provider.PreflightFailure = new("reauthorization-required", "reauthorization-required");
        var result = await fixture.Run("off", Owned);
        Assert.Equal("reauthorization-required", result.Outcome);
        Assert.False(result.Submitted);
        Assert.Equal("reauthorization-required", fixture.Power.Snapshot().Authentication);
        Assert.False(fixture.Power.HoldsRecovery);

        var duplicate = await fixture.Run("off", Owned);
        Assert.Equal("off-cooldown", duplicate.Outcome);
        Assert.Equal(1, fixture.Provider.Attempts);

        fixture.Clock.Advance(11);
        fixture.Provider.PreflightFailure = null;
        Assert.Equal("request-completed", (await fixture.Run("off", Owned)).Outcome);
        Assert.Equal(1, fixture.Provider.Submissions);
    }

    [Fact]
    public async Task UncertainOffRemainsHeldAndASeparateManualWakeCanClearIt()
    {
        var fixture = new Fixture();
        fixture.Provider.Terminal = new("helper-timeout", "ready", Submitted: true);
        Assert.Equal("helper-timeout", (await fixture.Run("off", Owned)).Outcome);
        Assert.True(fixture.Power.HoldsRecovery);
        Assert.Equal("unknown", fixture.Power.Snapshot().Inferred);

        Assert.Equal("cast-launch-requested", (await fixture.Run("on", Owned)).Outcome);
        Assert.Equal("on", fixture.Store.Desired);
        Assert.False(fixture.Power.HoldsRecovery);
        Assert.Equal(1, fixture.Provider.Submissions);
    }

    [Fact]
    public async Task FailedPersistentWritePreventsAssistantSubmission()
    {
        var fixture = new Fixture();
        fixture.Store.Writable = false;
        var result = await fixture.Run("off", Owned);
        Assert.Equal("intent-store-failed", result.Outcome);
        Assert.False(result.Submitted);
        Assert.False(fixture.Power.HoldsRecovery);
        Assert.Equal(0, fixture.Provider.Submissions);
    }

    [Fact]
    public async Task OffCompletionPlusIdleOffersInferenceOnlyAndItAgesOut()
    {
        var fixture = new Fixture();
        await fixture.Run("off", Owned);
        var render = new DisplayRenderStatus("waiting", null, null);
        fixture.Power.Observe(new("paused", CastState: "active"), render);
        Assert.Equal("unknown", fixture.Power.Snapshot().Inferred);

        fixture.Power.Observe(new("paused", CastState: "idle"), render);
        Assert.Equal("likely-off", fixture.Power.Snapshot().Inferred);
        Assert.Equal("unknown", fixture.Power.Snapshot().Actual);

        fixture.Clock.Advance(121);
        fixture.Power.Observe(new("paused", CastState: "idle"), render);
        Assert.Equal("unknown", fixture.Power.Snapshot().Inferred);
        Assert.True(fixture.Power.HoldsRecovery);
    }

    [Fact]
    public async Task AuthenticationCheckDoesNotCallPowerOrChangeDesiredState()
    {
        var fixture = new Fixture();
        var result = await fixture.Run("check-auth", Owned);
        Assert.Equal("authenticated", result.Outcome);
        Assert.Equal("ready", fixture.Power.Snapshot().Authentication);
        Assert.Equal("on", fixture.Power.Snapshot().Desired);
        Assert.Null(fixture.Power.Snapshot().LastCommand);
        Assert.Equal(0, fixture.Provider.Attempts);
    }

    [Fact]
    public void IntentStorageKeepsPersistedOffAndFailsClosedOnMalformedInput()
    {
        var directory = Directory.CreateTempSubdirectory("homeops-display-intent-");
        try
        {
            var store = new DisplayPowerIntentStore(directory.FullName, NullLogger.Instance);
            Assert.Equal("on", store.Read());
            Assert.True(store.TrySave("off"));
            Assert.Equal("off", new DisplayPowerIntentStore(directory.FullName, NullLogger.Instance).Read());
            File.WriteAllText(Path.Combine(directory.FullName, "power-intent"), "invalid content");
            Assert.Equal("unknown", store.Read());
            Assert.True(store.TrySave("on"));
            Assert.Equal("on", store.Read());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static DisplayPowerTarget Owned() => new("owned", "session-a");

    private sealed class Fixture
    {
        internal Clock Clock { get; } = new();
        internal Store Store { get; } = new();
        internal Provider Provider { get; } = new();
        internal PhysicalDisplayPower Power { get; }

        internal Fixture() => Power = new("ready", Store, Provider, Clock, NullLogger.Instance);

        internal Task<DisplayPowerResult> Run(string command, Func<DisplayPowerTarget> detect) =>
            Power.ExecuteAsync(command, _ => Task.FromResult(detect()),
                (commit, _) => Task.FromResult(commit() ? "cast-launch-requested" : "intent-store-failed"),
                CancellationToken.None);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class Store : IDisplayPowerIntentStore
    {
        internal string Desired { get; private set; } = "on";
        internal bool Writable { get; set; } = true;
        public string Read() => Desired;
        public bool TrySave(string desired)
        {
            if (!Writable)
                return false;
            Desired = desired;
            return true;
        }
    }

    private sealed class Provider : IPowerOffProvider
    {
        internal int Attempts { get; private set; }
        internal int Submissions { get; private set; }
        internal Action? BeforeCommit { get; set; }
        internal Action? AfterCommit { get; set; }
        internal PowerProviderReply? PreflightFailure { get; set; }
        internal PowerProviderReply Terminal { get; set; } = new("request-completed", "ready", Submitted: true);

        public Task<PowerProviderReply> CheckAuthenticationAsync(CancellationToken token) =>
            Task.FromResult(new PowerProviderReply("authenticated", "ready"));

        public async Task<PowerProviderReply> PowerOffAsync(Func<CancellationToken, Task<bool>> beforeSubmit, CancellationToken token)
        {
            Attempts++;
            BeforeCommit?.Invoke();
            if (PreflightFailure is { } failure)
                return failure;
            if (!await beforeSubmit(token))
                return new("guard-rejected", "ready");
            AfterCommit?.Invoke();
            Submissions++;
            return Terminal;
        }
    }
}
