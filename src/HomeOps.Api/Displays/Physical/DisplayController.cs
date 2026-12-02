namespace HomeOps.Api.Displays.Physical;

internal sealed class DisplayController(IDisplayCastTransport transport, TimeProvider clock, ILogger logger,
    IDisplaySessionReceiptStore? receipts = null)
{
    internal const string DashCastAppId = "5C3F0A3C";
    private const int MaxAttempts = 4;
    private static readonly TimeSpan RenderGrace = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ManualGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LaunchProofWindow = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan StableWindow = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _tick = new(1, 1);
    private readonly DateTimeOffset _startedAt = clock.GetUtcNow();
    private DisplaySessionReceipt? _receipt = receipts?.Load();
    private DateTimeOffset? _restartProofDeadline;
    private DisplayControllerStatus _status = new("starting");
    private CastReply? _cast;
    private LaunchEvidence? _launch;
    private bool _manualSession;
    private bool _restartAfterStop;
    private bool _pauseObserved;
    private int _attempts;
    private int _statusFailures;
    private DateTimeOffset? _nextAttemptAt;
    private DateTimeOffset? _nextStatusAt;
    private DateTimeOffset? _deferUntil;
    private DateTimeOffset? _staleSince;
    private DateTimeOffset? _healthySince;
    private DisplayCastCommandStatus? _lastCommand;

    internal DisplayControllerStatus Snapshot() => Volatile.Read(ref _status);

    internal async Task TickAsync(Func<DisplayDeliveryStatus> readDelivery, Func<bool> feedsCanBeServed,
        Func<bool> isPaused, CancellationToken token)
    {
        if (!await _tick.WaitAsync(0, token))
            return;

        try
        {
            if (_pauseObserved && !isPaused())
            {
                _attempts = 0;
                _nextAttemptAt = null;
            }

            var decision = await ReconcileAsync(readDelivery, feedsCanBeServed, isPaused, token);
            _pauseObserved = isPaused();
            Publish(_pauseObserved ? new("paused", "operator-hold") : decision);
        }
        finally
        {
            _tick.Release();
        }
    }

    internal async Task<DisplayPowerTarget> InspectPowerTargetAsync(Func<DisplayDeliveryStatus> readDelivery,
        CancellationToken token)
    {
        await _tick.WaitAsync(token);
        try
        {
            return await InspectPowerTargetCoreAsync(readDelivery, token);
        }
        finally
        {
            _tick.Release();
        }
    }

    internal Task<string> WakeAsync(Func<DisplayDeliveryStatus> readDelivery, Func<bool> feedsCanBeServed,
        Func<bool> commitWake, CancellationToken token) =>
        RelaunchAsync(readDelivery, feedsCanBeServed, commitWake, restartOnly: false, token);

    internal Task<string> RestartAsync(Func<DisplayDeliveryStatus> readDelivery, Func<bool> feedsCanBeServed,
        Func<bool> canRestart, CancellationToken token) =>
        RelaunchAsync(readDelivery, feedsCanBeServed, canRestart, restartOnly: true, token);

    private async Task<string> RelaunchAsync(Func<DisplayDeliveryStatus> readDelivery, Func<bool> feedsCanBeServed,
        Func<bool> commit, bool restartOnly, CancellationToken token)
    {
        await _tick.WaitAsync(token);
        try
        {
            var initial = await InspectPowerTargetCoreAsync(readDelivery, token, allowStaleOwner: restartOnly);
            if (initial.State == "blocked")
                return initial.Reason!;
            if (restartOnly && initial.State != "owned")
                return "owned-session-required";
            if (!feedsCanBeServed())
                return "data-unavailable";

            var target = await InspectPowerTargetCoreAsync(readDelivery, token, allowStaleOwner: restartOnly);
            if (target.State == "blocked")
                return target.Reason!;
            if (restartOnly && (target.State != "owned" || target.SessionId != initial.SessionId))
                return "ownership-changed";
            token.ThrowIfCancellationRequested();
            if (!commit())
                return restartOnly ? "recovery-held" : "intent-store-failed";

            // An explicit relaunch starts a new retry window.
            _deferUntil = null;
            _manualSession = false;
            _nextAttemptAt = null;
            _attempts = 0;
            if (target.State == "owned")
            {
                var stop = await SendCommandAsync("stop", token, expectedSessionId: target.SessionId);
                if (stop is not { Outcome: "ok", State: "idle" })
                    return "cast-stop-unconfirmed";

                target = await InspectPowerTargetCoreAsync(readDelivery, token);
                if (target.State != "idle")
                    return "cast-stop-unconfirmed";
            }

            ForgetOwnership();
            _healthySince = null;
            _staleSince = null;
            if (restartOnly && !commit())
                return "recovery-held";

            var decision = await LaunchAsync(token, continuingRecovery: _attempts > 0);
            Publish(decision);
            return decision.State == "awaiting-render" && _lastCommand?.Outcome == "ok"
                ? "cast-launch-requested" : "cast-launch-unconfirmed";
        }
        finally
        {
            _tick.Release();
        }
    }

    private async Task<DisplayPowerTarget> InspectPowerTargetCoreAsync(Func<DisplayDeliveryStatus> readDelivery,
        CancellationToken token, bool allowStaleOwner = false)
    {
        if (readDelivery().Listener != "listening")
            return new("blocked", Reason: "delivery-unavailable");

        _cast = await transport.SendAsync("status", token);
        if (_cast.Outcome != "ok")
            return new("blocked", Reason: "receiver-unavailable");

        var delivery = readDelivery();
        if (delivery.Listener != "listening")
            return new("blocked", Reason: "delivery-unavailable");
        if (_cast.State == "idle")
            return new("idle");
        if (!IsActive(_cast))
            return new("blocked", Reason: "receiver-unavailable");

        if (CheckActiveOwnership(delivery.Render, clock.GetUtcNow()) is { } unowned)
            return new("blocked", Reason: unowned.Reason);
        return (allowStaleOwner || RenderIsCurrent(delivery.Render))
            ? new("owned", _launch!.SessionId)
            : new("blocked", Reason: "render-proof-stale");
    }

    private async Task<Decision> ReconcileAsync(Func<DisplayDeliveryStatus> readDelivery, Func<bool> feedsCanBeServed,
        Func<bool> isPaused, CancellationToken token)
    {
        if (readDelivery().Listener != "listening")
        {
            _healthySince = null;
            return new("delivery-unavailable", "listener-not-ready");
        }

        if (clock.GetUtcNow() < _nextStatusAt)
            return new("receiver-unavailable", _cast?.Outcome, _nextStatusAt);

        _cast = await transport.SendAsync("status", token);
        if (_cast.Outcome != "ok" || (_cast.State != "idle" && !IsActive(_cast)))
        {
            _healthySince = null;
            _staleSince = null;
            _statusFailures = Math.Min(4, _statusFailures + 1);
            _nextStatusAt = clock.GetUtcNow().Add(Backoff(_statusFailures));
            return new("receiver-unavailable", _cast.Outcome, _nextStatusAt);
        }

        _statusFailures = 0;
        _nextStatusAt = null;
        return IsActive(_cast)
            ? await ReconcileActiveAsync(readDelivery, feedsCanBeServed, isPaused, token)
            : await ReconcileIdleAsync(feedsCanBeServed, isPaused, token);
    }

    private async Task<Decision> ReconcileActiveAsync(Func<DisplayDeliveryStatus> readDelivery,
        Func<bool> feedsCanBeServed, Func<bool> isPaused, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var delivery = readDelivery();
        var render = delivery.Render;
        if (CheckActiveOwnership(render, now) is { } unowned)
            return unowned;

        var launch = _launch!;
        if (RenderIsCurrent(render))
        {
            _restartAfterStop = false;
            _staleSince = null;
            if (delivery.OverviewFeed.State != "fresh" || delivery.ClaudeFeed.State != "fresh")
            {
                _healthySince = null;
                return new("data-unavailable", "render-current-feeds-not-fresh");
            }

            if (render.State == "degraded")
            {
                _healthySince = null;
                return new("render-degraded", "render-current-with-widget-or-layout-issues");
            }

            _healthySince ??= now;
            if (now - _healthySince >= StableWindow)
            {
                _attempts = 0;
                _nextAttemptAt = null;
            }
            return new("healthy");
        }

        _healthySince = null;
        _staleSince ??= now;
        var graceUntil = _staleSince.Value.Add(RenderGrace);
        if (now < graceUntil)
            return new("receiver-grace", "render-stale", graceUntil);

        if (isPaused())
            return new("paused", "operator-hold");
        if (CheckRetryWindow(now) is { } waiting)
            return waiting;
        if (!feedsCanBeServed())
            return new("data-unavailable", "delivery-projection-unavailable");

        // A renderer may send a new proof while Cast status or the cache check is in flight.
        var latest = readDelivery().Render;
        if (latest.Report?.LaunchId != launch.LaunchId || latest.Report.DocumentId != launch.DocumentId)
            return DeferToActiveSession("render-ownership-changed");
        if (RenderIsCurrent(latest))
        {
            _staleSince = null;
            return new("monitoring", "render-resumed");
        }

        if (isPaused())
            return new("paused", "operator-hold");
        _restartAfterStop = true;
        await SendCommandAsync("stop", token, expectedSessionId: launch.SessionId);
        return new("recovering", "stale-render-stop-requested", _nextAttemptAt);
    }

    private async Task<Decision> ReconcileIdleAsync(Func<bool> feedsCanBeServed, Func<bool> isPaused, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        _healthySince = null;
        _staleSince = null;
        if (_manualSession)
        {
            _deferUntil = now.Add(ManualGrace);
            _manualSession = false;
        }
        else if ((_launch is not null || _receipt is not null) && !_restartAfterStop)
        {
            _deferUntil = now.Add(RenderGrace);
        }
        ForgetOwnership();

        if (_deferUntil is { } deferUntil && now < deferUntil)
            return new("receiver-grace", "waiting-after-session-exit", deferUntil);

        if (isPaused())
            return new("paused", "operator-hold");
        if (CheckRetryWindow(now, continuingRecovery: _restartAfterStop) is { } waiting)
            return waiting;
        if (!feedsCanBeServed())
            return new("data-unavailable", "delivery-projection-unavailable");
        if (isPaused())
            return new("paused", "operator-hold");

        return await LaunchAsync(token, _restartAfterStop);
    }

    private async Task<Decision> LaunchAsync(CancellationToken token, bool continuingRecovery)
    {
        var launchId = Guid.NewGuid().ToString("N");
        var attemptedAt = clock.GetUtcNow();
        var reply = await SendCommandAsync("launch", token, launchId, continuingRecovery: continuingRecovery);
        _restartAfterStop = false;

        if (reply is { Outcome: "ok" or "ambiguous", AppId: DashCastAppId, SessionId: { Length: > 0 } sessionId } &&
            IsActive(reply))
        {
            _cast = reply;
            var proofDeadline = clock.GetUtcNow().Add(LaunchProofWindow);
            _launch = new(sessionId, launchId, attemptedAt, proofDeadline);
            return new("awaiting-render", "launch-proof-pending", proofDeadline);
        }

        if (IsActive(reply))
        {
            _cast = reply;
            return DeferToActiveSession();
        }

        return new("backoff", "launch-unconfirmed", _nextAttemptAt);
    }

    private async Task<CastReply> SendCommandAsync(string operation, CancellationToken token, string? launchId = null,
        string? expectedSessionId = null, bool continuingRecovery = false)
    {
        if (!continuingRecovery)
            _attempts++;

        var reply = await transport.SendAsync(operation, token, launchId, expectedSessionId);
        var now = clock.GetUtcNow();
        _lastCommand = new(operation, reply.Outcome, now);
        _nextAttemptAt = now.Add(Backoff(Math.Max(1, _attempts)));
        logger.LogInformation("Physical display Cast {Operation} returned {Outcome}", operation, reply.Outcome);
        return reply;
    }

    private Decision? CheckRetryWindow(DateTimeOffset now, bool continuingRecovery = false)
    {
        if (_attempts >= MaxAttempts && !continuingRecovery)
            return new("retry-exhausted", "automatic-retry-limit");
        return now < _nextAttemptAt ? new("backoff", "automatic-retry-delay", _nextAttemptAt) : null;
    }

    private Decision? CheckActiveOwnership(DisplayRenderStatus render, DateTimeOffset now)
    {
        if (_cast?.AppId != DashCastAppId)
            return DeferToActiveSession();

        if (_launch is not { } launch)
            return RestoreOwnership(render, now);
        if (_cast.SessionId != launch.SessionId)
            return DeferToActiveSession();

        var hasTaggedRender = render.Report?.LaunchId == launch.LaunchId && render.LastRenderAt >= launch.RequestedAt;
        if (launch.DocumentId is null)
        {
            if (hasTaggedRender && RenderIsCurrent(render) && render.LastRenderAt <= launch.ProofDeadline)
            {
                ConfirmOwnership(launch, render.Report!);
                return null;
            }

            return now >= launch.ProofDeadline ? DeferToActiveSession("launch-proof-expired") :
                new("awaiting-render", "launch-proof-pending", launch.ProofDeadline);
        }

        return hasTaggedRender && render.Report!.DocumentId == launch.DocumentId ? null :
            DeferToActiveSession("render-ownership-changed");
    }

    private Decision? RestoreOwnership(DisplayRenderStatus render, DateTimeOffset now)
    {
        if (_receipt is not { } receipt || _cast?.SessionId != receipt.SessionId)
            return DeferToActiveSession();

        var deadline = _restartProofDeadline ??= now.Add(LaunchProofWindow);
        if (render.LastRenderAt >= _startedAt && render.Report is { } report)
        {
            if (report.LaunchId != receipt.LaunchId || report.DocumentId != receipt.DocumentId)
                return DeferToActiveSession("restart-proof-mismatch");
            if (RenderIsCurrent(render) && render.LastRenderAt <= deadline && report.Sequence > receipt.Sequence)
            {
                // Receipt evidence permits rechecking the specific old session and renderer after startup.
                // A new heartbeat is required before the controller regains authority over either.
                ConfirmOwnership(new(receipt.SessionId, receipt.LaunchId, _startedAt, deadline), report);
                return null;
            }
        }

        return now >= deadline ? DeferToActiveSession("restart-proof-expired") :
            new("awaiting-render", "restart-proof-pending", deadline);
    }

    private void ConfirmOwnership(LaunchEvidence launch, RenderHeartbeat report)
    {
        _launch = launch with { DocumentId = report.DocumentId };
        _receipt = new(launch.SessionId, launch.LaunchId, report.DocumentId, report.Sequence);
        receipts?.Save(_receipt);
    }

    private void ForgetOwnership()
    {
        _launch = null;
        _restartProofDeadline = null;
        if (_receipt is not null)
        {
            _receipt = null;
            receipts?.Save(null);
        }
    }

    private Decision DeferToActiveSession(string? reason = null)
    {
        ForgetOwnership();
        _manualSession = true;
        _restartAfterStop = false;
        _healthySince = null;
        _staleSince = null;

        return _cast?.AppId == DashCastAppId
            ? new("ambiguous", reason ?? "dashcast-session-unowned")
            : new("busy", "unrelated-cast-session");
    }

    private void Publish(Decision decision)
    {
        var ownership = _launch?.DocumentId is not null ? "owned" : _launch is not null || _receipt is not null ? "provisional" :
            _cast?.AppId == DashCastAppId ? "ambiguous" : "none";
        var snapshot = new DisplayControllerStatus(decision.State, decision.Reason, _cast?.State, _cast?.AppId,
            _cast?.SessionId, ownership, _attempts, decision.RecheckAt, _lastCommand, transport.HelperPid,
            transport.HelperGeneration);
        if (snapshot.State != _status.State || snapshot.Reason != _status.Reason)
            logger.LogInformation("Physical display controller state {State} ({Reason})", snapshot.State, snapshot.Reason);
        Volatile.Write(ref _status, snapshot);
    }

    private static bool IsActive(CastReply reply) =>
        reply is { State: "active", AppId.Length: > 0, SessionId.Length: > 0 };

    private static bool RenderIsCurrent(DisplayRenderStatus render) => render.State is "fresh" or "degraded";

    private static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(1 << (attempts + 1));

    private sealed record Decision(string State, string? Reason = null, DateTimeOffset? RecheckAt = null);

    private sealed record LaunchEvidence(string SessionId, string LaunchId, DateTimeOffset RequestedAt,
        DateTimeOffset ProofDeadline, string? DocumentId = null);
}

internal sealed record DisplayControllerStatus(string State, string? Reason = null, string? CastState = null,
    string? CastAppId = null, string? CastSessionId = null, string Ownership = "none", int Attempts = 0,
    DateTimeOffset? RecheckAt = null, DisplayCastCommandStatus? LastCommand = null, int? HelperPid = null,
    int HelperGeneration = 0);

internal sealed record DisplayCastCommandStatus(string Operation, string Outcome, DateTimeOffset At);

internal sealed record DisplayPowerTarget(string State, string? SessionId = null, string? Reason = null);
