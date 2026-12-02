using System.Threading.Channels;
using HomeOps.Api.Acquisition;

namespace HomeOps.Api.Displays.Physical;

internal sealed class DisplayPresenceService(
    IConfiguration configuration,
    SmartThingsMotionMonitor motion,
    PhysicalDisplayControllerService controller,
    TimeProvider clock,
    ILogger<DisplayPresenceService> logger,
    DisplayOperationalHistory? history = null) : BackgroundService
{
    private readonly object _gate = new();
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);
    private string _runtime = "starting";
    private DisplayPresencePolicy? _policy;
    private string? _activeTransition;

    internal DisplayPresenceRuntimeStatus Snapshot()
    {
        lock (_gate)
            return new(_runtime, _policy?.Snapshot(), _activeTransition, motion.Snapshot().Reason);
    }

    internal bool Change(string command)
    {
        lock (_gate)
        {
            if (_runtime != "running" || _policy is null)
                return false;

            var saved = command switch
            {
                "hold" => _policy.SetHeld(true),
                "resume" => _policy.SetHeld(false),
                _ => _policy.ChangeMode(command)
            };

            if (saved)
            {
                Refresh(_policy);
                _changes.Writer.TryWrite(true);
            }
            return saved;
        }
    }

    internal bool HoldForManualPower()
    {
        lock (_gate)
            return _runtime != "running" || Change("hold");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Task<DisplayPowerResult>? action = null;
        try
        {
            var options = configuration.GetSection(DisplayPresenceOptions.Section).Get<DisplayPresenceOptions>() ?? new();
            if (!options.Enabled)
            {
                SetRuntime("disabled");
                return;
            }

            var cast = configuration.GetSection(PhysicalDisplayControllerOptions.Section)
                .Get<PhysicalDisplayControllerOptions>();
            var power = configuration.GetSection(PhysicalDisplayPowerOptions.Section).Get<PhysicalDisplayPowerOptions>();
            var directory = cast is { Enabled: true } && cast.IsValid()
                ? controller.StateDirectory(cast.ReceiverId!) : null;
            if (directory is null || !options.IsValid() || power is not { Enabled: true } ||
                !configuration.GetValue<bool>("SmartThings:Enabled"))
            {
                SetRuntime("invalid-configuration");
                logger.LogWarning("Physical display presence requires enabled SmartThings, display power and a configured motion point");
                return;
            }

            var scope = $"{Guid.Parse(options.SensorDeviceId):D}|{options.SensorPointKey}";
            var policy = new DisplayPresencePolicy(options, new DisplayPresenceStore(directory, scope, logger), clock, logger);
            lock (_gate)
            {
                _policy = policy;
                _runtime = "running";
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                if (action is { IsCompleted: true })
                {
                    var result = await action;
                    lock (_gate)
                    {
                        policy.Complete(result.Command, result);
                        history?.RecordAction("presence", result.Command, result.Outcome);
                        _activeTransition = null;
                    }
                    action = null;
                }

                string? command;
                lock (_gate)
                {
                    var decision = Refresh(policy);
                    var castState = controller.Snapshot();
                    command = action is null && castState.Runtime == "running" && !castState.Paused
                        ? decision.Action : null;
                    if (command is not null)
                        _activeTransition = command;
                }

                if (command is not null)
                    action = ExecuteAsync(command, policy, stoppingToken);

                await WaitForChangeAsync(action, stoppingToken);
            }

            SetRuntime("stopped");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            SetRuntime("stopped");
        }
        catch (Exception error)
        {
            controller.SetPresenceRecoveryHold(true);
            SetRuntime("faulted");
            logger.LogError("Physical display presence stopped ({FailureType})", error.GetType().Name);
        }
        finally
        {
            if (action is not null)
                await action;
        }
    }

    private DisplayPresenceDecision Refresh(DisplayPresencePolicy policy)
    {
        var decision = policy.Observe(motion.Snapshot(), controller.PowerStatus(), controller.Snapshot().Cast);
        controller.SetPresenceRecoveryHold(decision.Status.RecoveryHeld);
        history?.ObservePresence(decision.Status);
        return decision;
    }

    private async Task<DisplayPowerResult> ExecuteAsync(string command, DisplayPresencePolicy policy,
        CancellationToken token)
    {
        try
        {
            return await controller.ExecutePowerAsync(command, token, () =>
            {
                lock (_gate)
                    return !controller.Snapshot().Paused && Refresh(policy).Action == command;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(command, "cancelled");
        }
        catch (Exception error)
        {
            logger.LogWarning("Physical display presence command failed ({FailureType})", error.GetType().Name);
            return new(command, "transition-failed");
        }
    }

    private async Task WaitForChangeAsync(Task? action, CancellationToken stoppingToken)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var sensor = motion.WaitForChangeAsync(waiting.Token);
        var control = _changes.Reader.ReadAsync(waiting.Token).AsTask();
        var timer = Task.Delay(TimeSpan.FromSeconds(1), clock, waiting.Token);
        await Task.WhenAny(sensor, control, timer, action ?? timer);
        await waiting.CancelAsync();
    }

    private void SetRuntime(string state)
    {
        lock (_gate)
            _runtime = state;
    }
}

internal sealed record DisplayPresenceRuntimeStatus(string Runtime, DisplayPresenceStatus? Policy,
    string? ActiveTransition, string? SensorReason);
