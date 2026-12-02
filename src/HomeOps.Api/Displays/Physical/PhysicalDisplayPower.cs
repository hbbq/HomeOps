namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayPower
{
    private static readonly TimeSpan OffCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InferenceWindow = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private readonly IDisplayPowerIntentStore? _store;
    private readonly IPowerOffProvider? _provider;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private DisplayPowerStatus _status;

    internal PhysicalDisplayPower(string runtime, IDisplayPowerIntentStore? store, IPowerOffProvider? provider,
        TimeProvider clock, ILogger logger)
    {
        _store = store;
        _provider = provider;
        _clock = clock;
        _logger = logger;
        var desired = store?.Read() ?? (runtime == "disabled" ? "on" : "unknown");
        _status = new(runtime, desired, "unknown", "unknown", desired != "on");
    }

    internal DisplayPowerStatus Snapshot()
    {
        lock (_gate)
            return _status;
    }

    internal bool HoldsRecovery => Snapshot().RecoveryHeld;

    internal async Task<DisplayPowerResult> ExecuteAsync(string command,
        Func<CancellationToken, Task<DisplayPowerTarget>> assess,
        Func<Func<bool>, CancellationToken, Task<string>> wake, CancellationToken token)
    {
        if (_provider is null || Snapshot().Runtime != "ready")
            return new(command, "disabled");

        if (command == "check-auth")
        {
            var authentication = await _provider.CheckAuthenticationAsync(token);
            ObserveAuthentication(authentication);
            return new(command, authentication.Outcome, false);
        }

        string outcome;
        bool? submitted = null;
        switch (command)
        {
            case "on":
                outcome = await wake(() => SetDesired("on"), token);
                break;
            case "off":
                (outcome, submitted) = await PowerOffAsync(assess, token);
                break;
            default:
                return new(command, "invalid-command");
        }

        lock (_gate)
            _status = _status with { LastCommand = new(command, outcome, _clock.GetUtcNow(), submitted),
                Inferred = "unknown", Evidence = null };
        _logger.LogInformation("Physical display power {Command} returned {Outcome}", command, outcome);
        return new(command, outcome, submitted);
    }

    private async Task<(string Outcome, bool Submitted)> PowerOffAsync(
        Func<CancellationToken, Task<DisplayPowerTarget>> assess, CancellationToken token)
    {
        var before = Snapshot();
        if (before.NextOffAttemptAt > _clock.GetUtcNow())
            return ("off-cooldown", false);

        var initial = await assess(token);
        if (initial.State != "owned" || initial.SessionId is null)
            return (initial.Reason ?? "owned-session-required", false);

        lock (_gate)
            _status = _status with { RecoveryHeld = true, NextOffAttemptAt = _clock.GetUtcNow() + OffCooldown };

        var committed = false;
        var mayHaveSubmitted = false;
        string? blocked = null;
        try
        {
            var response = await _provider!.PowerOffAsync(async guardToken =>
            {
                var current = await assess(guardToken);
                if (current.State != "owned" || current.SessionId != initial.SessionId)
                {
                    blocked = current.Reason == "presence-changed" ? current.Reason : "ownership-changed";
                    return false;
                }

                if (!SetDesired("off"))
                {
                    blocked = "intent-store-failed";
                    return false;
                }

                committed = true;
                return true;
            }, token);
            mayHaveSubmitted = response.Submitted;
            ObserveAuthentication(response);
            return (blocked ?? response.Outcome, response.Submitted);
        }
        catch
        {
            // A replaceable provider that throws after commit leaves dispatch uncertain.
            mayHaveSubmitted = committed;
            throw;
        }
        finally
        {
            if (committed && !mayHaveSubmitted && before.Desired is "on" or "off")
                SetDesired(before.Desired);
            lock (_gate)
                _status = _status with { RecoveryHeld = _status.Desired != "on" };
        }
    }

    private bool SetDesired(string desired)
    {
        if (_store?.TrySave(desired) != true)
            return false;
        lock (_gate)
            _status = _status with { Desired = desired, RecoveryHeld = desired != "on", Inferred = "unknown",
                Evidence = null };
        return true;
    }

    private void ObserveAuthentication(PowerProviderReply response)
    {
        lock (_gate)
            _status = _status with
            {
                Authentication = response.Authentication, LastAuthenticationOutcome = response.Outcome,
                LastAuthenticationAt = _clock.GetUtcNow()
            };
    }

    internal void Observe(DisplayControllerStatus cast, DisplayRenderStatus render)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var inferred = "unknown";
            string? evidence = null;
            if (_status.Desired == "on" &&
                cast is { Ownership: "owned", CastState: "active", LastCommand: { Operation: "launch", Outcome: "ok" } wake } &&
                now - wake.At <= InferenceWindow && render.State is "fresh" or "degraded")
            {
                inferred = "likely-on";
                evidence = "fresh-cast-launch-and-render";
            }
            else if (_status.Desired == "off" && cast.CastState == "idle" &&
                _status.LastCommand is { Command: "off", Outcome: "request-completed" } off &&
                now - off.At <= InferenceWindow)
            {
                inferred = "likely-off";
                evidence = "assistant-completed-and-cast-idle";
            }

            _status = _status with { Inferred = inferred, Evidence = evidence };
        }
    }
}

internal sealed class PhysicalDisplayPowerOptions
{
    internal const string Section = PhysicalDisplayOptions.Section + ":Power";
    public bool Enabled { get; set; }
    public string Language { get; set; } = "en-GB";
}

internal sealed record DisplayPowerStatus(string Runtime, string Desired, string Inferred, string Actual,
    bool RecoveryHeld, string? Evidence = null, string Authentication = "unchecked",
    string? LastAuthenticationOutcome = null, DateTimeOffset? LastAuthenticationAt = null,
    DateTimeOffset? NextOffAttemptAt = null, DisplayPowerCommand? LastCommand = null);

internal sealed record DisplayPowerCommand(string Command, string Outcome, DateTimeOffset At, bool? Submitted);
internal sealed record DisplayPowerResult(string Command, string Outcome, bool? Submitted = null);
