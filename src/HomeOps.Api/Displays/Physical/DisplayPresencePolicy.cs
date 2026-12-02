using HomeOps.Api.Acquisition;

namespace HomeOps.Api.Displays.Physical;

internal sealed class DisplayPresencePolicy
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private const int MaxDeferredAttempts = 3;

    private readonly DisplayPresenceOptions _options;
    private readonly IDisplayPresenceStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private DisplayPresenceRecord _saved;
    private DisplayPresenceStatus _status;
    private string? _actionIntent;
    private DateTimeOffset? _retryAt;
    private int _deferredAttempts;
    private bool _actionBlocked;
    private bool _storeDirty;
    private DateTimeOffset? _storeRetryAt;

    internal DisplayPresencePolicy(DisplayPresenceOptions options, IDisplayPresenceStore store, TimeProvider clock, ILogger logger)
    {
        _options = options;
        _store = store;
        _clock = clock;
        _logger = logger;
        _saved = store.Load() is { } saved && saved.IsValid() && (saved.LastMotionAt is null || saved.LastMotionAt <= clock.GetUtcNow())
            ? WithConfiguredDelay(saved)
            : new(DisplayPresenceOptions.NormalizeMode(options.Mode) ?? DisplayPresenceOptions.Auto,
                false, null, null, options.OffDelaySeconds, null);
        _status = new(_saved.Mode, _saved.Held, "unknown", true, "waiting", "startup",
            _saved.LastMotionAt, _saved.OffDeadline, null, "waiting", null, null, null, null,
            _options.OffDelaySeconds);
    }

    internal DisplayPresenceStatus Snapshot()
    {
        lock (_gate)
            return _status;
    }

    internal bool ChangeMode(string mode)
    {
        lock (_gate)
        {
            if (DisplayPresenceOptions.NormalizeMode(mode) is not { } normalized)
                return false;
            if (normalized == _saved.Mode)
                return true;
            if (!TryChangeControls(_saved with { Mode = normalized }))
                return false;

            _status = _status with { Mode = normalized, RecoveryHeld = true };
            return true;
        }
    }

    internal bool SetHeld(bool held)
    {
        lock (_gate)
        {
            if (held == _saved.Held)
                return true;
            if (!TryChangeControls(_saved with { Held = held }))
                return false;

            _status = _status with { Held = held, RecoveryHeld = true };
            return true;
        }
    }

    internal DisplayPresenceDecision Observe(SmartThingsMotionObservation motion, DisplayPowerStatus? power,
        DisplayControllerStatus? cast)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var sensorStatus = SensorStatus(motion, now);
            var usableStatus = sensorStatus is "fresh" or "checking" or "history-unavailable";
            var state = _saved;
            if (usableStatus && motion.LastMotionAt is { } observed && observed >= DateTimeOffset.UnixEpoch &&
                observed <= now && (state.LastMotionAt is null || observed > state.LastMotionAt) &&
                motion.LastMotionReceivedAt is { } received && IsRecent(received, now))
            {
                state = state with { LastMotionAt = observed, OffDeadline = observed.AddSeconds(_options.OffDelaySeconds) };
            }

            var automatic = AutoDemand(state, motion.Active, sensorStatus, now);
            if (automatic.Desired is { } autoDesired)
                state = state with { AutoDesired = autoDesired };

            if (state != _saved)
            {
                _saved = state;
                _storeDirty = true;
            }
            if (_storeDirty && now >= (_storeRetryAt ?? now))
            {
                _storeDirty = !_store.TrySave(state);
                _storeRetryAt = _storeDirty ? now + RetryInterval : null;
            }

            var desired = state.Mode switch
            {
                DisplayPresenceOptions.AlwaysOn => "on",
                DisplayPresenceOptions.AlwaysOff => "off",
                _ => state.AutoDesired ?? KnownPowerIntent(power)
            };
            var reason = state.Mode switch
            {
                DisplayPresenceOptions.AlwaysOn => "mode-always-on",
                DisplayPresenceOptions.AlwaysOff => "mode-always-off",
                _ => automatic.Reason
            };
            var useSensor = state.Mode == DisplayPresenceOptions.Auto;
            var nextTransition = useSensor && usableStatus && state.OffDeadline > now ? state.OffDeadline : null;
            if (desired != _actionIntent)
                ResetAction(desired);

            var status = new DisplayPresenceStatus(state.Mode, state.Held, desired, desired != "on",
                "monitoring", reason, state.LastMotionAt, state.OffDeadline, nextTransition, sensorStatus,
                motion.Active, motion.ConfirmedAt, motion.LastMotionAt, motion.LastMotionReceivedAt,
                _options.OffDelaySeconds, _status.LastTransition);

            return Decide(status, automatic.Desired is not null || !useSensor, power, cast, now);
        }
    }

    internal void Complete(string action, DisplayPowerResult result)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            _status = _status with { LastTransition = new(action, result.Outcome, now, result.Submitted) };
            if (action != _actionIntent)
                return;

            if (result.Submitted != true && result.Outcome is "presence-changed" or "guard-rejected")
                return;

            if (result.Submitted != true && result.Outcome is "power-command-in-progress" or "off-cooldown" or
                "controller-unavailable" or "delivery-unavailable" or "receiver-unavailable" or "data-unavailable" or
                "ownership-changed" or "owned-session-required" or "render-proof-stale" or "unrelated-cast-session" or
                "dashcast-session-unowned" or "restart-proof-pending" or "launch-proof-pending")
            {
                _deferredAttempts++;
                if (_deferredAttempts < MaxDeferredAttempts)
                {
                    _retryAt = now + RetryInterval;
                    return;
                }
            }

            // A submitted or ambiguous command is never repeated for the same intent.
            _actionBlocked = true;
            _retryAt = null;
        }
    }

    private DisplayPresenceDecision Decide(DisplayPresenceStatus status, bool hasDemand, DisplayPowerStatus? power,
        DisplayControllerStatus? cast, DateTimeOffset now)
    {
        if (_storeDirty)
            return Publish(status with { State = "waiting", Reason = "presence-store-unavailable",
                RecoveryHeld = true, NextTransitionAt = _storeRetryAt });
        if (status.Held)
            return Publish(status with { State = "held", Reason = "operator-hold", RecoveryHeld = true, NextTransitionAt = null });
        if (!hasDemand)
            return Publish(status with { State = "waiting" });

        var on = status.Desired == "on";
        if (power?.Runtime != "ready")
            return Publish(status with { State = "waiting", Reason = "power-controller-unavailable" });
        if ((on && power.Desired == "on") || (!on && (power.Desired == "off" || cast?.CastState == "idle")))
            return Publish(status with { State = on ? "present" : "inactive" });
        if (cast?.Ownership != "owned" && !(on && cast?.CastState == "idle") ||
            cast?.CastState is not ("active" or "idle"))
        {
            return Publish(status with { State = "waiting", Reason = "waiting-for-cast-ownership" });
        }

        if (_actionBlocked)
            return Publish(status with { State = "waiting", Reason = "automatic-attempt-settled" });
        if (_retryAt is { } retry && retry > now)
            return Publish(status with { State = "waiting", Reason = "power-command-deferred",
                NextTransitionAt = status.NextTransitionAt is { } scheduled && scheduled < retry ? scheduled : retry });

        return Publish(status with { State = on ? "activation-requested" : "standby-requested" }, status.Desired);
    }

    private DisplayPresenceDecision Publish(DisplayPresenceStatus status, string? action = null)
    {
        if (status.State != _status.State || status.Reason != _status.Reason || status.Desired != _status.Desired)
            _logger.LogInformation("Physical display presence {State} ({Reason}), desired {Desired}",
                status.State, status.Reason, status.Desired);
        _status = status;
        return new(status, action);
    }

    private bool TryChangeControls(DisplayPresenceRecord state)
    {
        if (!_store.TrySave(state))
            return false;

        _saved = state;
        _storeDirty = false;
        _storeRetryAt = null;
        ResetAction(null);
        return true;
    }

    private void ResetAction(string? desired)
    {
        _actionIntent = desired;
        _retryAt = null;
        _actionBlocked = false;
        _deferredAttempts = 0;
    }

    private DisplayPresenceRecord WithConfiguredDelay(DisplayPresenceRecord state)
    {
        if (state.OffDelaySeconds == _options.OffDelaySeconds)
            return state;

        _storeDirty = true;
        return state with { OffDelaySeconds = _options.OffDelaySeconds,
            OffDeadline = state.LastMotionAt?.AddSeconds(_options.OffDelaySeconds) };
    }

    private string SensorStatus(SmartThingsMotionObservation motion, DateTimeOffset now)
    {
        if (motion.Status is not ("fresh" or "checking" or "history-unavailable"))
            return motion.Status;
        if (motion.ConfirmedAt is not { } confirmed)
            return "waiting";
        return IsRecent(confirmed, now) ? motion.Status : "stale";
    }

    private bool IsRecent(DateTimeOffset at, DateTimeOffset now) =>
        at <= now && now - at <= TimeSpan.FromSeconds(_options.SensorStaleAfterSeconds);

    private static (string? Desired, string Reason) AutoDemand(
        DisplayPresenceRecord state, bool? active, string sensorStatus, DateTimeOffset now)
    {
        if (sensorStatus is not ("fresh" or "checking" or "history-unavailable"))
            return (null, "sensor-" + sensorStatus);
        if (state.OffDeadline > now)
            return ("on", "motion-window-active");
        if (active == true)
            return (null, "waiting-for-inactive");
        if (sensorStatus != "fresh" || active != false)
            return (null, "sensor-" + (sensorStatus == "fresh" ? "state-unknown" : sensorStatus));
        return state.OffDeadline is not null ? ("off", "inactivity-deadline-reached") : (null, "waiting-for-motion");
    }

    private static string KnownPowerIntent(DisplayPowerStatus? power) =>
        power?.Desired is "on" or "off" ? power.Desired : "unknown";
}

internal sealed record DisplayPresenceDecision(DisplayPresenceStatus Status, string? Action);

internal sealed record DisplayPresenceStatus(string Mode, bool Held, string Desired, bool RecoveryHeld, string State,
    string Reason, DateTimeOffset? LastMotionAt, DateTimeOffset? OffDeadline, DateTimeOffset? NextTransitionAt,
    string SensorStatus, bool? SensorActive, DateTimeOffset? SensorConfirmedAt, DateTimeOffset? ObservedMotionAt,
    DateTimeOffset? ObservedMotionReceivedAt, int OffDelaySeconds, DisplayPresenceTransition? LastTransition = null);

internal sealed record DisplayPresenceTransition(string Action, string Outcome, DateTimeOffset At, bool? Submitted);
