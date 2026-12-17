using System.Threading.Channels;
using HomeOps.Api.Operations;

namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayControllerService(
    IConfiguration configuration,
    PhysicalDisplayGateway gateway,
    DisplayDeliveryHealth health,
    TimeProvider clock,
    ILogger<PhysicalDisplayControllerService> logger,
    string? stateRoot = null,
    DisplayOperationalHistory? history = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private string _runtimeState = "starting";
    private DisplayController? _controller;
    private int _paused;
    private int _presenceRecoveryHeld = configuration["PhysicalDisplay:Presence:Enabled"] is { } enabled &&
        !enabled.Equals("false", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    private readonly Channel<bool> _reconcile = Channel.CreateBounded<bool>(1);

    internal void SetPresenceRecoveryHold(bool hold)
    {
        var value = hold ? 1 : 0;
        if (Interlocked.Exchange(ref _presenceRecoveryHeld, value) != value)
            _reconcile.Writer.TryWrite(true);
    }
    private readonly SemaphoreSlim _castOperations = new(1, 1);
    private readonly SemaphoreSlim _powerRequests = new(1, 1);
    private PhysicalDisplayPower? _power;
    private CancellationToken _stopping;

    internal PhysicalDisplayControllerStatus Snapshot() =>
        new(Volatile.Read(ref _runtimeState), IsPaused(), Volatile.Read(ref _controller)?.Snapshot());

    internal DisplayPowerStatus? PowerStatus() => Volatile.Read(ref _power)?.Snapshot();

    internal bool SetPaused(bool paused)
    {
        if (Volatile.Read(ref _runtimeState) != "running")
            return false;

        var value = paused ? 1 : 0;
        if (Interlocked.Exchange(ref _paused, value) != value)
            logger.LogInformation("Physical display supervision {OperatorAction}", paused ? "paused" : "resumed");
        return true;
    }

    private bool IsPaused() => Volatile.Read(ref _paused) != 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        PhysicalDisplayControllerOptions options;
        PhysicalDisplayNetwork? network;
        try
        {
            options = configuration.GetSection(PhysicalDisplayControllerOptions.Section)
                .Get<PhysicalDisplayControllerOptions>() ?? new();
            if (!options.Enabled)
            {
                Volatile.Write(ref _runtimeState, "disabled");
                return;
            }

            var delivery = configuration.GetSection(PhysicalDisplayOptions.Section).Get<PhysicalDisplayOptions>();
            network = delivery is { Enabled: true } ? delivery.Network() : null;
            if (network is null || !options.IsValid())
            {
                InvalidConfiguration();
                return;
            }
        }
        catch (InvalidOperationException)
        {
            InvalidConfiguration();
            return;
        }

        try
        {
            history?.Initialize(options.ReceiverId!);
            await using var transport = new DisplayCastTransport(options, network, logger);
            var directory = StateDirectory(options.ReceiverId!);
            var receipts = directory is null ? null : new DisplaySessionReceiptStore(directory,
                $"{Guid.Parse(options.ReceiverId!):D}|{options.ReceiverName}|{network.ReceiverAddress}|{network.Origin}|{configuration["PhysicalDisplay:Profile"]}", logger);
            var controller = new DisplayController(transport, clock, logger, receipts);
            var power = CreatePower(options, directory);
            _stopping = stoppingToken;
            Volatile.Write(ref _controller, controller);
            Volatile.Write(ref _power, power);
            Volatile.Write(ref _runtimeState, "running");
            while (!stoppingToken.IsCancellationRequested)
            {
                await _castOperations.WaitAsync(stoppingToken);
                try
                {
                    await controller.TickAsync(health.Snapshot, gateway.CanServeFeeds,
                        () => IsPaused() || power.HoldsRecovery || Volatile.Read(ref _presenceRecoveryHeld) != 0, stoppingToken);
                    var cast = controller.Snapshot();
                    power.Observe(cast, health.Snapshot().Render);
                    history?.ObserveCast(cast);
                    history?.ObservePower(power.Snapshot());
                }
                finally
                {
                    _castOperations.Release();
                }
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var timer = Task.Delay(Interval, clock, wake.Token);
                var changed = _reconcile.Reader.ReadAsync(wake.Token).AsTask();
                await Task.WhenAny(timer, changed);
                await wake.CancelAsync();
            }

            Volatile.Write(ref _runtimeState, "stopped");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            Volatile.Write(ref _runtimeState, "stopped");
        }
        catch (Exception error)
        {
            Volatile.Write(ref _runtimeState, "faulted");
            logger.LogError("Physical display supervision stopped ({FailureType})", error.GetType().Name);
        }
    }

    internal async Task<DisplayPowerResult> ExecutePowerAsync(string command, CancellationToken token,
        Func<bool>? isCurrent = null)
    {
        var controller = Volatile.Read(ref _controller);
        var power = Volatile.Read(ref _power);
        if (Volatile.Read(ref _runtimeState) != "running" || controller is null || power is null)
            return new(command, "controller-unavailable");
        if (!await _powerRequests.WaitAsync(0, token))
            return new(command, "power-command-in-progress");

        try
        {
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
            if (command == "check-auth")
                return await RunAsync();

            // Drain the current tick and exclude all automatic Cast commands until the
            // manual command, including both off ownership checks, has finished.
            await _castOperations.WaitAsync(active.Token);
            try { return await RunAsync(); }
            finally { _castOperations.Release(); }

            Task<DisplayPowerResult> RunAsync() =>
                isCurrent?.Invoke() == false
                    ? Task.FromResult(new DisplayPowerResult(command, "presence-changed"))
                    : power.ExecuteAsync(command, Assess, Wake, active.Token);

            async Task<DisplayPowerTarget> Assess(CancellationToken ct)
            {
                if (isCurrent?.Invoke() == false)
                    return new("blocked", Reason: "presence-changed");
                var target = await controller.InspectPowerTargetAsync(health.Snapshot, ct);
                return isCurrent?.Invoke() == false ? new("blocked", Reason: "presence-changed") : target;
            }

            async Task<string> Wake(Func<bool> commit, CancellationToken ct)
            {
                var superseded = false;
                var outcome = await controller.WakeAsync(health.Snapshot, gateway.CanServeFeeds, () =>
                {
                    superseded = isCurrent?.Invoke() == false;
                    return !superseded && commit();
                }, ct);
                return superseded ? "presence-changed" : outcome;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            return new(command, "cancelled");
        }
        finally
        {
            _powerRequests.Release();
        }
    }

    internal async Task<DisplayPowerResult> RestartDashboardAsync(CancellationToken token)
    {
        var controller = Volatile.Read(ref _controller);
        if (Volatile.Read(ref _runtimeState) != "running" || controller is null)
            return Result("controller-unavailable");
        if (!await _powerRequests.WaitAsync(0, token))
            return Result("power-command-in-progress");

        try
        {
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
            await _castOperations.WaitAsync(active.Token);
            try
            {
                bool CanRestart() => !IsPaused() && Volatile.Read(ref _presenceRecoveryHeld) == 0 &&
                    Volatile.Read(ref _power)?.HoldsRecovery == false;
                var outcome = CanRestart()
                    ? await controller.RestartAsync(health.Snapshot, gateway.CanServeFeeds, CanRestart, active.Token)
                    : "recovery-held";
                history?.ObserveCast(controller.Snapshot());
                return Result(outcome);
            }
            finally
            {
                _castOperations.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            return Result("cancelled");
        }
        finally
        {
            _powerRequests.Release();
        }

        DisplayPowerResult Result(string outcome)
        {
            history?.RecordAction("cast", "restart", outcome);
            return new("restart", outcome);
        }
    }

    private PhysicalDisplayPower CreatePower(PhysicalDisplayControllerOptions castOptions, string? directory)
    {
        var store = directory is null ? null : new DisplayPowerIntentStore(directory, logger);
        try
        {
            var options = configuration.GetSection(PhysicalDisplayPowerOptions.Section).Get<PhysicalDisplayPowerOptions>() ?? new();
            if (!options.Enabled)
                return new("disabled", store, null, clock, logger);
            if (options.Language is "en-GB" or "en-US" && directory is not null)
                return new("ready", store,
                    new AssistantPowerOffProvider(castOptions.PythonPath!, castOptions.ReceiverName!, options.Language, logger),
                    clock, logger);
        }
        catch (InvalidOperationException) { }

        logger.LogWarning("Physical display power requires a supported Assistant locale and local state storage");
        return new("invalid-configuration", store, null, clock, logger);
    }

    internal string? StateDirectory(string receiverId)
    {
        var root = stateRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return root.Length == 0 ? null : Path.Combine(root, "BQ", "HomeOps", "PhysicalDisplay",
            Guid.Parse(receiverId).ToString("N"));
    }

    private void InvalidConfiguration()
    {
        Volatile.Write(ref _runtimeState, "invalid-configuration");
        logger.LogWarning("Physical display supervision requires enabled delivery, a Python path and a receiver identity");
    }
}

internal sealed record PhysicalDisplayControllerStatus(string Runtime, bool Paused, DisplayControllerStatus? Cast);

internal static class PhysicalDisplayEndpoints
{
    private const string Root = "/api/operations/physical-display";
    private const string ControlHeader = "X-HomeOps-Display-Control";

    internal static void MapPhysicalDisplay(this WebApplication app)
    {
        app.MapGet(Root, (HttpContext context, DisplayDeliveryHealth health, PhysicalDisplayControllerService controller) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!OperationsCenterExtensions.IsDirectLocalRequest(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var delivery = health.Snapshot();
            var render = delivery.Render with
            {
                Report = delivery.Render.Report is { } report ? report with { LaunchId = null } : null
            };
            return Results.Ok(new { delivery.Listener, delivery.Profile, render, delivery.OverviewFeed, delivery.ClaudeFeed,
                foreverArtLockScreen = context.RequestServices.GetService<ForeverArtLockScreen>()?.Status,
                controller = controller.Snapshot(), power = controller.PowerStatus(),
                presence = context.RequestServices.GetService<DisplayPresenceService>()?.Snapshot(),
                events = context.RequestServices.GetService<DisplayOperationalHistory>()?.Snapshot() ?? [] });
        }).ExcludeFromDescription();

        app.MapPost(Root + "/pause", (HttpContext context, PhysicalDisplayControllerService service) =>
            SetPaused(context, service, true)).ExcludeFromDescription();
        app.MapPost(Root + "/resume", (HttpContext context, PhysicalDisplayControllerService service) =>
            SetPaused(context, service, false)).ExcludeFromDescription();


        app.MapPost(Root + "/restart", async (HttpContext context, PhysicalDisplayControllerService service) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!IsLocalControlRequest(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(await service.RestartDashboardAsync(context.RequestAborted));
        }).ExcludeFromDescription();
        foreach (var command in new[] { "on", "off", "check-auth" })
        {
            app.MapPost(Root + "/power/" + command, async (HttpContext context, PhysicalDisplayControllerService service) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!IsLocalControlRequest(context))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (command is "on" or "off" &&
                    context.RequestServices.GetService<DisplayPresenceService>()?.HoldForManualPower() == false)
                    return Results.Conflict(new DisplayPowerResult(command, "presence-hold-unavailable"));
                var result = await service.ExecutePowerAsync(command, context.RequestAborted);
                if (command != "check-auth")
                    context.RequestServices.GetService<DisplayOperationalHistory>()?.RecordAction("power", command, result.Outcome);
                return Results.Ok(result);
            }).ExcludeFromDescription();
        }
        foreach (var command in new[] { "auto", "always-on", "always-off", "hold", "resume" })
        {
            app.MapPost(Root + "/presence/" + command, (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!IsLocalControlRequest(context))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return context.RequestServices.GetService<DisplayPresenceService>()?.Change(command) == true
                    ? Results.NoContent() : Results.Conflict();
            }).ExcludeFromDescription();
        }
    }

    private static IResult SetPaused(HttpContext context, PhysicalDisplayControllerService service, bool paused)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsLocalControlRequest(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        return service.SetPaused(paused) ? Results.NoContent() : Results.Conflict();
    }

    internal static bool IsLocalControlRequest(HttpContext context, bool hasJsonPayload = false)
    {
        var request = context.Request;
        var origin = request.Headers.Origin.ToString();
        return OperationsCenterExtensions.IsDirectLocalRequest(context) &&
            request.Headers[ControlHeader].ToString() == "1" &&
            (hasJsonPayload ? request.ContentLength is > 0 and <= 4096 : request.ContentLength is not > 0) &&
            !request.Headers.ContainsKey("Transfer-Encoding") &&
            (origin.Length == 0 || origin == $"{request.Scheme}://{request.Host.Value}");
    }
}
