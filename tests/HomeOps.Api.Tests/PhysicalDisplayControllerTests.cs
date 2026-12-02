using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class PhysicalDisplayControllerTests
{
    private const string DashCast = DisplayController.DashCastAppId;
    private const string DocumentId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task IdleLaunchesAndHealthyOwnedSessionIsLeftAlone()
    {
        var fixture = new Fixture();
        await fixture.Tick();
        Assert.Equal("awaiting-render", fixture.Status.State);
        Assert.Equal("provisional", fixture.Status.Ownership);

        fixture.ConfirmLaunch();
        await fixture.Tick();
        Assert.Equal("healthy", fixture.Status.State);
        Assert.Equal("owned", fixture.Status.Ownership);
        Assert.Equal("session-1", fixture.Status.CastSessionId);

        fixture.Clock.Advance(61);
        fixture.ConfirmLaunch();
        await fixture.Tick();
        Assert.Equal("healthy", fixture.Status.State);
        Assert.Equal(0, fixture.Status.Attempts);
        Assert.Equal("launch", Assert.Single(fixture.Transport.Commands).Operation);
    }

    [Theory]
    [InlineData(DashCast, "ambiguous")]
    [InlineData("12345678", "busy")]
    public async Task ExistingAppRemainsUntouchedAndGetsAGracePeriodAfterItEnds(string app, string state)
    {
        var fixture = new Fixture();
        fixture.Transport.CastStatus = new("ok", "active", app, "outside-session");
        fixture.ConfirmLaunch(new string('f', 32));

        await fixture.Tick();
        fixture.Clock.Advance(40);
        await fixture.Tick();
        Assert.Equal(state, fixture.Status.State);
        Assert.Empty(fixture.Transport.Commands);

        fixture.Transport.CastStatus = Idle;
        await fixture.Tick();
        Assert.Equal("receiver-grace", fixture.Status.State);
        Assert.Equal(fixture.Clock.GetUtcNow().AddSeconds(30), fixture.Status.RecheckAt);
        fixture.Clock.Advance(29);
        await fixture.Tick();
        Assert.Empty(fixture.Transport.Commands);
        fixture.Clock.Advance(1);
        await fixture.Tick();
        Assert.Equal("launch", Assert.Single(fixture.Transport.Commands).Operation);
    }

    [Fact]
    public async Task UnmatchedRenderProofPreventsAdoptingOrStoppingSession()
    {
        var fixture = new Fixture { LaunchOutcome = "ambiguous" };
        await fixture.Tick();
        Assert.Equal("provisional", fixture.Status.Ownership);
        fixture.ConfirmLaunch(new string('f', 32));
        fixture.Clock.Advance(25);

        await fixture.Tick();
        Assert.Equal("ambiguous", fixture.Status.State);
        Assert.Equal("launch-proof-expired", fixture.Status.Reason);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task MatchingTaggedRenderCanConfirmAmbiguouslyAcknowledgedLaunch()
    {
        var fixture = new Fixture { LaunchOutcome = "ambiguous" };
        await fixture.StartHealthy();
        Assert.Equal("owned", fixture.Status.Ownership);
        Assert.Equal("ambiguous", fixture.Status.LastCommand?.Outcome);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task NewDocumentDuringOwnedSessionInvalidatesOwnership()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.ConfirmLaunch(documentId: new string('b', 32));
        await fixture.Tick();

        Assert.Equal("ambiguous", fixture.Status.State);
        Assert.Equal("render-ownership-changed", fixture.Status.Reason);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task SessionReplacementInvalidatesOwnershipEvenForTheSameApp()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.Transport.CastStatus = new("ok", "active", DashCast, "other-dashcast");

        await fixture.Tick();
        Assert.Equal("ambiguous", fixture.Status.Ownership);
        Assert.Equal("other-dashcast", fixture.Status.CastSessionId);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task LiveRendererWithUnavailableFeedsNeverRestarts()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.FeedsCanBeServed = false;
        fixture.FeedState = "unavailable";
        fixture.Clock.Advance(62);
        fixture.ConfirmLaunch();
        await fixture.Tick();

        Assert.Equal("data-unavailable", fixture.Status.State);
        Assert.Equal("render-current-feeds-not-fresh", fixture.Status.Reason);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task StaleReceiverRecoversOnlyAfterGraceAndSuccessfulIndependentFeedProbe()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.MarkRenderStale();
        fixture.FeedsCanBeServed = false;
        fixture.FeedState = "unavailable";
        await fixture.Tick();
        Assert.Equal("receiver-grace", fixture.Status.State);
        fixture.Clock.Advance(8);
        await fixture.Tick();
        Assert.Equal("data-unavailable", fixture.Status.State);
        Assert.Equal("delivery-projection-unavailable", fixture.Status.Reason);
        Assert.Single(fixture.Transport.Commands);

        fixture.FeedsCanBeServed = true;
        await fixture.Tick();
        Assert.Equal("recovering", fixture.Status.State);
        var stop = fixture.Transport.Commands.Last();
        Assert.Equal("stop", stop.Operation);
        Assert.Equal("session-1", stop.ExpectedSessionId);
        Assert.Equal(2, fixture.Status.Attempts);

        fixture.Clock.Advance(7);
        await fixture.Tick();
        Assert.Equal(2, fixture.Transport.Commands.Count);
        fixture.Clock.Advance(1);
        await fixture.Tick();
        Assert.Equal("awaiting-render", fixture.Status.State);
        Assert.Equal(2, fixture.Status.Attempts);
        Assert.Equal("session-2", fixture.Status.CastSessionId);
        fixture.FeedState = "fresh";
        fixture.ConfirmLaunch(documentId: new string('b', 32));
        await fixture.Tick();
        Assert.Equal("healthy", fixture.Status.State);
        Assert.Equal(new[] { "launch", "stop", "launch" }, fixture.Transport.Commands.Select(command => command.Operation));
    }

    [Fact]
    public async Task RendererResumingDuringCacheProbeAvoidsAnUnnecessaryStop()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.MarkRenderStale();
        await fixture.Tick();
        fixture.Clock.Advance(8);
        fixture.AfterFeedProbe = fixture.ConfirmLatestLaunch;

        await fixture.Tick();
        Assert.Equal("render-resumed", fixture.Status.Reason);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task UnexpectedExitRelauchesAfterGraceWithoutIssuingStop()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.Transport.CastStatus = Idle;
        await fixture.Tick();
        Assert.Equal("receiver-grace", fixture.Status.State);
        fixture.Clock.Advance(7);
        await fixture.Tick();
        Assert.Single(fixture.Transport.Commands);
        fixture.Clock.Advance(1);
        await fixture.Tick();
        Assert.Equal(new[] { "launch", "launch" }, fixture.Transport.Commands.Select(command => command.Operation));
    }

    [Fact]
    public async Task LaunchRetriesBackOffAndCapUntilExplicitResume()
    {
        var fixture = new Fixture { LaunchOutcome = "timeout" };
        await fixture.Tick();
        Assert.Single(fixture.Transport.Commands);
        fixture.Clock.Advance(3);
        await fixture.Tick();
        Assert.Single(fixture.Transport.Commands);
        fixture.Clock.Advance(1);
        await fixture.Tick();
        fixture.Clock.Advance(8);
        await fixture.Tick();
        fixture.Clock.Advance(16);
        await fixture.Tick();
        fixture.Clock.Advance(60);
        await fixture.Tick();

        Assert.Equal("retry-exhausted", fixture.Status.State);
        Assert.Equal(4, fixture.Transport.Commands.Count);
        fixture.Paused = true;
        await fixture.Tick();
        Assert.Equal("paused", fixture.Status.State);
        Assert.Equal(4, fixture.Transport.Commands.Count);
        fixture.Paused = false;
        await fixture.Tick();
        Assert.Equal(5, fixture.Transport.Commands.Count);
    }

    [Fact]
    public async Task OperatorPauseDuringAProbePreventsTheQueuedLaunch()
    {
        var fixture = new Fixture();
        fixture.AfterFeedProbe = () => fixture.Paused = true;
        await fixture.Tick();
        Assert.Equal("paused", fixture.Status.State);
        Assert.Empty(fixture.Transport.Commands);

        fixture.AfterFeedProbe = null;
        fixture.Paused = false;
        await fixture.Tick();
        Assert.Equal("launch", Assert.Single(fixture.Transport.Commands).Operation);
    }

    [Fact]
    public async Task HelperReconnectionPreservesFreshRenderAndSessionOwnership()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        var originalStatus = fixture.Transport.CastStatus;
        fixture.Transport.CastStatus = CastReply.Unknown("helper-exited");
        fixture.Transport.HelperPid = null;
        await fixture.Tick();
        Assert.Equal("receiver-unavailable", fixture.Status.State);
        Assert.Equal("helper-exited", fixture.Status.Reason);
        Assert.Equal("owned", fixture.Status.Ownership);

        fixture.Clock.Advance(4);
        fixture.Transport.CastStatus = originalStatus;
        fixture.Transport.HelperGeneration++;
        fixture.Transport.HelperPid = 11;
        await fixture.Tick();
        Assert.Equal("healthy", fixture.Status.State);
        Assert.Equal(2, fixture.Status.HelperGeneration);
        Assert.Equal(11, fixture.Status.HelperPid);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task RestartNeedsAnAdvancingPostStartHeartbeatBeforeRestoringExactOwnership()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        var receipt = Assert.IsType<DisplaySessionReceipt>(fixture.Receipts.Receipt);
        fixture.Clock.Advance(5);
        fixture.Restart();

        await fixture.Tick();
        Assert.Equal("restart-proof-pending", fixture.Status.Reason);
        Assert.Equal("provisional", fixture.Status.Ownership);
        Assert.Equal("blocked", (await fixture.Inspect()).State);

        fixture.ConfirmLaunch(sequence: receipt.Sequence);
        await fixture.Tick();
        Assert.Equal("restart-proof-pending", fixture.Status.Reason);
        fixture.ConfirmLaunch(sequence: receipt.Sequence + 1);
        await fixture.Tick();

        Assert.Equal("healthy", fixture.Status.State);
        Assert.Equal("owned", fixture.Status.Ownership);
        Assert.Equal("session-1", (await fixture.Inspect()).SessionId);
        Assert.Equal(receipt.Sequence + 1, fixture.Receipts.Receipt?.Sequence);
        Assert.Single(fixture.Transport.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartCannotAdoptAMismatchOrAcceptEvidenceAfterItsDeadline(bool differentDocument)
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.Clock.Advance(5);
        fixture.Restart();
        await fixture.Tick();

        if (differentDocument)
            fixture.ConfirmLaunch(documentId: new string('b', 32), sequence: 2);
        else
        {
            fixture.Clock.Advance(26);
            fixture.ConfirmLaunch(sequence: 2);
        }
        await fixture.Tick();

        Assert.Equal("ambiguous", fixture.Status.State);
        Assert.Equal(differentDocument ? "restart-proof-mismatch" : "restart-proof-expired", fixture.Status.Reason);
        Assert.Null(fixture.Receipts.Receipt);
        Assert.Empty(fixture.Transport.Commands.Skip(1));
    }

    [Fact]
    public async Task RestartCannotUseTheReceiptForAnotherCastSessionEvenWithATaggedHeartbeat()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.Clock.Advance(5);
        fixture.Restart();
        fixture.Transport.CastStatus = new("ok", "active", DashCast, "another-session");
        fixture.ConfirmLaunch(sequence: 2);
        await fixture.Tick();

        Assert.Equal("ambiguous", fixture.Status.State);
        Assert.Null(fixture.Receipts.Receipt);
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task ManualWakeUsesAFreshLaunchAndRechecksIdleAfterStoppingAnExactOwnedSession()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        var before = fixture.Transport.StatusReads;
        var persisted = false;

        var outcome = await fixture.Wake(() =>
        {
            // The requested intent is committed before the existing session can be stopped.
            Assert.Single(fixture.Transport.Commands);
            persisted = true;
            return true;
        });

        Assert.True(persisted);
        Assert.Equal("cast-launch-requested", outcome);
        Assert.Equal(3, fixture.Transport.StatusReads - before);
        Assert.Equal(new[] { "launch", "stop", "launch" }, fixture.Transport.Commands.Select(command => command.Operation));
        Assert.Equal("session-1", fixture.Transport.Commands[1].ExpectedSessionId);
        Assert.NotEqual(fixture.Transport.Commands[0].LaunchId, fixture.Transport.Commands[2].LaunchId);
        Assert.Equal("session-2", fixture.Status.CastSessionId);
        Assert.Equal("provisional", fixture.Status.Ownership);
        Assert.Null(fixture.Receipts.Receipt);
    }

    [Fact]
    public async Task FailedIntentCommitOrFreshGuardLeavesTheActiveCastUntouched()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        Assert.Equal("intent-store-failed", await fixture.Wake(() => false));
        Assert.Single(fixture.Transport.Commands);

        fixture.AfterFeedProbe = () => fixture.Transport.CastStatus = new("ok", "active", "12345678", "other-session");
        Assert.Equal("unrelated-cast-session", await fixture.Wake(() => throw new InvalidOperationException()));
        Assert.Single(fixture.Transport.Commands);
        Assert.Null(fixture.Receipts.Receipt);
    }

    [Fact]
    public async Task ManualWakeCannotInterruptAnUnownedOrStaleCastSession()
    {
        var fixture = new Fixture();
        fixture.Transport.CastStatus = new("ok", "active", DashCast, "unowned");
        Assert.Equal("dashcast-session-unowned", await fixture.Wake(() => throw new InvalidOperationException()));
        Assert.Empty(fixture.Transport.Commands);

        fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.MarkRenderStale();
        Assert.Equal("render-proof-stale", await fixture.Wake(() => throw new InvalidOperationException()));
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task ManualWakeWaitsWhenTheExactStopCannotBeConfirmed()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.Transport.StopReply = CastReply.Unknown("timeout");

        Assert.Equal("cast-stop-unconfirmed", await fixture.Wake(() => true));
        Assert.Equal(new[] { "launch", "stop" }, fixture.Transport.Commands.Select(command => command.Operation));
    }

    [Fact]
    public async Task DashboardRestartUsesOnlyTheExactOwnedSessionAndAcceptsItsStaleProof()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.MarkRenderStale();

        Assert.Equal("cast-launch-requested", await fixture.RestartDashboard(() => true));
        Assert.Equal(new[] { "launch", "stop", "launch" }, fixture.Transport.Commands.Select(command => command.Operation));
        Assert.Equal("session-1", fixture.Transport.Commands[1].ExpectedSessionId);
    }

    [Fact]
    public async Task DashboardRestartLeavesAnIdleOrReplacedSessionAlone()
    {
        var idle = new Fixture();
        Assert.Equal("owned-session-required", await idle.RestartDashboard(() => true));
        Assert.Empty(idle.Transport.Commands);

        var fixture = new Fixture();
        await fixture.StartHealthy();
        fixture.AfterFeedProbe = () => fixture.Transport.CastStatus = Idle;
        Assert.Equal("ownership-changed", await fixture.RestartDashboard(() => true));
        Assert.Single(fixture.Transport.Commands);
    }

    [Fact]
    public async Task DashboardRestartRechecksRecoveryHoldBeforeLaunch()
    {
        var fixture = new Fixture();
        await fixture.StartHealthy();
        var checks = 0;

        Assert.Equal("recovery-held", await fixture.RestartDashboard(() => ++checks == 1));
        Assert.Equal(new[] { "launch", "stop" }, fixture.Transport.Commands.Select(command => command.Operation));
    }

    private static readonly CastReply Idle = new("ok", "idle");

    private sealed class Fixture
    {
        private DisplayController _controller;
        private DisplayRenderStatus _render = new("waiting", null, null);

        internal Fixture()
        {
            _controller = new(Transport, Clock, NullLogger.Instance, Receipts);
        }

        internal TestClock Clock { get; } = new();
        internal TestTransport Transport { get; } = new();
        internal MemoryReceiptStore Receipts { get; } = new();
        internal DisplayControllerStatus Status => _controller.Snapshot();
        internal bool FeedsCanBeServed { get; set; } = true;
        internal string FeedState { get; set; } = "fresh";
        internal bool Paused { get; set; }
        internal Action? AfterFeedProbe { get; set; }
        internal string LaunchOutcome { set => Transport.LaunchOutcome = value; }

        internal Task Tick() => _controller.TickAsync(Delivery, Probe, () => Paused, CancellationToken.None);
        internal Task<DisplayPowerTarget> Inspect() => _controller.InspectPowerTargetAsync(Delivery, CancellationToken.None);
        internal Task<string> Wake(Func<bool> commit) => _controller.WakeAsync(Delivery, Probe, commit, CancellationToken.None);
        internal Task<string> RestartDashboard(Func<bool> allow) =>
            _controller.RestartAsync(Delivery, Probe, allow, CancellationToken.None);
        internal void Restart() => _controller = new(Transport, Clock, NullLogger.Instance, Receipts);

        internal async Task StartHealthy()
        {
            await Tick();
            ConfirmLaunch();
            await Tick();
            Assert.Equal("healthy", Status.State);
        }

        internal void ConfirmLatestLaunch() => ConfirmLaunch();

        internal void ConfirmLaunch(string? launchId = null, string documentId = DocumentId, int sequence = 1)
        {
            launchId ??= Transport.Commands.Last(command => command.Operation == "launch").LaunchId;
            _render = new("fresh", Clock.GetUtcNow(), new(documentId, sequence, 1280, 720, 720, 10, 0, launchId));
        }

        internal void MarkRenderStale()
        {
            Clock.Advance(21);
            _render = _render with { State = "stale" };
        }

        private DisplayDeliveryStatus Delivery()
        {
            var feed = new DisplayFeedStatus(FeedState, Clock.GetUtcNow(), Clock.GetUtcNow(), null, "disabled");
            return new("listening", "overview-c2", _render, feed, feed);
        }

        private bool Probe()
        {
            AfterFeedProbe?.Invoke();
            return FeedsCanBeServed;
        }
    }

    private sealed class MemoryReceiptStore : IDisplaySessionReceiptStore
    {
        internal DisplaySessionReceipt? Receipt { get; private set; }

        public DisplaySessionReceipt? Load() => Receipt;

        public void Save(DisplaySessionReceipt? receipt) => Receipt = receipt;
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class TestTransport : IDisplayCastTransport
    {
        private int _launchCount;

        public int? HelperPid { get; set; } = 10;
        public int HelperGeneration { get; set; } = 1;
        internal CastReply CastStatus { get; set; } = Idle;
        internal string LaunchOutcome { get; set; } = "ok";
        internal CastReply? StopReply { get; set; }
        internal int StatusReads { get; private set; }
        internal List<Command> Commands { get; } = [];

        public Task<CastReply> SendAsync(string operation, CancellationToken token, string? launchId = null,
            string? expectedSessionId = null)
        {
            if (operation == "status")
            {
                StatusReads++;
                return Task.FromResult(CastStatus);
            }

            Commands.Add(new(operation, launchId, expectedSessionId));
            if (operation == "launch")
            {
                if (LaunchOutcome is not ("ok" or "ambiguous"))
                    return Task.FromResult(CastReply.Unknown(LaunchOutcome));

                CastStatus = new("ok", "active", DashCast, $"session-{++_launchCount}");
                return Task.FromResult(CastStatus with { Outcome = LaunchOutcome });
            }

            Assert.Equal("stop", operation);
            Assert.Equal(CastStatus.SessionId, expectedSessionId);
            if (StopReply is not null)
                return Task.FromResult(StopReply);

            CastStatus = Idle;
            return Task.FromResult(CastStatus);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record Command(string Operation, string? LaunchId, string? ExpectedSessionId);
}
