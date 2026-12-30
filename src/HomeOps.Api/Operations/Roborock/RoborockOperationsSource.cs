using System.ComponentModel;
using System.Text.Json;
using HomeOps.Api.History;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class RoborockOperationsSource(
    IOptions<OperationsOptions> options, TimeProvider clock, IHostApplicationLifetime lifetime,
    RoborockMapCache maps, ILogger<RoborockOperationsSource> logger, ActivityRecorder? history = null)
    : IOperationsSource, IAsyncDisposable
{
    internal const string SourceKey = "roborockS5";
    private const int MaxStatusReply = 4 * 1024;
    private const int MaxMapReply = BoundedPng.MaxBytes * 4 / 3 + 2048;
    private static readonly string HelperPath = Path.Combine(AppContext.BaseDirectory, "Operations", "Roborock", "roborock_s5.py");
    private readonly RoborockOptions _options = options.Value.RoborockS5;
    private readonly RoborockState _state = new();
    private RoborockHelper? _lan;
    private RoborockHelper? _cloud;
    private RoborockHelper? _historyHelper;
    private Task<RoborockHelperReply?>? _historyFetch;
    private int _historyFailures;
    private RoborockCleaningRecord? _recordedCleaning;
    private DateTimeOffset _historyDue;
    private string? _previousHistoryState;
    private Task? _mapFetch;
    private DateTimeOffset _mapDue;
    private readonly RoborockMapRetries _retries = new();
    private int _lanFailures;
    private bool _active;

    public string Key => SourceKey;
    public OperationsSourceOptions Options => _options;
    private int ActiveInterval => Math.Clamp(_options.IntervalSeconds, 3, 10);
    public int IntervalSeconds => _lanFailures > 0
        ? Math.Min(60, ActiveInterval * (1 << Math.Min(_lanFailures, 4)))
        : _active ? ActiveInterval : Math.Clamp(_options.IdleIntervalSeconds, ActiveInterval, 60);
    private TimeSpan MapInterval => TimeSpan.FromSeconds(Math.Clamp(_options.MapIntervalSeconds, 15, 120));
    private TimeSpan MapFreshFor => TimeSpan.FromSeconds(Math.Max(60, MapInterval.TotalSeconds * 2));

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(_options.PythonPath) ||
            !File.Exists(_options.PythonPath) || !File.Exists(HelperPath))
            return new(null, null, NotConfigured: true);

        _lan ??= new(_options.PythonPath, HelperPath);
        RoborockStatus status;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var reply = await _lan.ExchangeAsync("status", null, MaxStatusReply, timeout.Token);
            status = reply.Status ?? throw new IOException("Vacuum status is unavailable.");
            if (status.StateCode is < 0 or > 255 || status.BatteryPercent is < 0 or > 100 ||
                status.CleaningSeconds < 0 || !double.IsFinite(status.CleanedAreaM2) || status.CleanedAreaM2 < 0)
                throw new InvalidDataException("Invalid vacuum status.");
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            _lanFailures = Math.Min(5, _lanFailures + 1);
            throw;
        }

        _lanFailures = 0;
        var observedAt = clock.GetUtcNow();
        var telemetry = _state.Observe(status, observedAt);
        _active = telemetry.State is "cleaning" or "returning" or "paused" or "error";
        var refreshMap = telemetry.State is "cleaning" or "returning";
        var run = _state.RunGeneration;

        if (_options.MapEnabled && refreshMap &&
            (_mapFetch is null || _mapFetch.IsCompleted) && observedAt >= _mapDue)
        {
            _mapDue = observedAt + MapInterval;
            await QueueMapAsync(run, cancellationToken);
        }

        if (history is not null)
            await RecordCleaningAsync(history, status, telemetry, cancellationToken);
        if (_options.MapEnabled)
            telemetry = telemetry with { Map = maps.Describe(refreshMap || telemetry.CleaningSeconds.HasValue ? run : 0) };
        return new(telemetry, observedAt, telemetry.State, SucceededAt: observedAt);
    }

    private async Task RecordCleaningAsync(ActivityRecorder recorder, RoborockStatus status,
        RoborockTelemetry telemetry, CancellationToken cancellationToken)
    {
        var sample = RoborockHistory.Observe(status, telemetry, _state.RunRestarted);
        var observedAt = telemetry.ObservedAt;
        if (_historyFetch is { IsCompleted: true })
        {
            var reply = await _historyFetch;
            var available = reply is { Error: null };
            recorder.RecordCheck("cleaning", observedAt, available);
            _historyFailures = available ? 0 : Math.Min(5, _historyFailures + 1);
            if (!available)
                _historyDue = observedAt.AddMinutes(1 << _historyFailures);
            if (reply?.CleaningRecord is { } record && record != _recordedCleaning &&
                record.ToSample(observedAt) is { } result)
            {
                await recorder.RecordAsync(result, cancellationToken);
                _recordedCleaning = record;
            }
            _historyFetch = null;
        }

        await recorder.RecordAsync(sample, cancellationToken);
        var ended = (_previousHistoryState is "cleaning" or "paused" or "returning") &&
            sample.State is "docked" or "idle" or "interrupted";
        if (ended || _state.RunRestarted)
            _historyDue = observedAt;
        _previousHistoryState = sample.State;
        if (_historyFetch is null && observedAt >= _historyDue)
        {
            _historyDue = observedAt + TimeSpan.FromMinutes(2);
            _historyHelper ??= new(_options.PythonPath, HelperPath);
            _historyFetch = FetchCleaningRecordAsync(_historyHelper, lifetime.ApplicationStopping);
        }
    }

    private static async Task<RoborockHelperReply?> FetchCleaningRecordAsync(
        RoborockHelper helper, CancellationToken stoppingToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            return await helper.ExchangeAsync("cleaningRecord", null, MaxStatusReply, timeout.Token);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            return null;
        }
    }

    private async Task QueueMapAsync(long run, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1800));
            var reply = await _lan!.ExchangeAsync("mapReference", null, MaxStatusReply, timeout.Token);
            if (reply.Reference is not { Length: > 0 and <= 1024 } reference || reference.Any(char.IsControl))
            {
                RetryReference(reply);
                return;
            }
            _cloud ??= new(_options.PythonPath, HelperPath);
            _mapFetch = FetchMapAsync(run, reference, lifetime.ApplicationStopping);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            RetryReference(null);
        }
    }

    private void RetryReference(RoborockHelperReply? reply)
    {
        var delay = _retries.ReferenceFailed(ActiveInterval, reply?.RetryAfterSeconds);
        _mapDue = clock.GetUtcNow() + delay;
        if (_retries.ReferenceFailures == 1)
            logger.LogWarning("Roborock map reference unavailable. Retrying in {Seconds}s", delay.TotalSeconds);
    }

    private async Task FetchMapAsync(long run, string reference, CancellationToken stoppingToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var reply = await _cloud!.ExchangeAsync("map", reference, MaxMapReply, timeout.Token);
            var now = clock.GetUtcNow();
            if (reply.MapPng is null ||
                !maps.Store(Convert.FromBase64String(reply.MapPng), run, now, MapFreshFor,
                    _options.LabelRoom(reply.MapGeometry)))
            {
                ScheduleMapRetry(reply, "image-unavailable");
                return;
            }
            _retries.Reset();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsReadFailure(error) || error is FormatException)
        {
            ScheduleMapRetry(null, "download-failed");
        }
    }

    private void ScheduleMapRetry(RoborockHelperReply? reply, string fallback)
    {
        var reason = reply?.Error switch
        {
            "cloud_auth_required" or "cloud_credentials_unavailable" => "authentication-required",
            "cloud_rate_limited" => "throttled",
            _ => fallback
        };
        var backoff = _retries.CloudFailed(MapInterval);
        if (reason == "authentication-required")
            backoff = Math.Max(backoff, 900);
        if (reason == "throttled")
            backoff = Math.Max(backoff, 300);
        _mapDue = clock.GetUtcNow() + TimeSpan.FromSeconds(
            Math.Max(Math.Min(3600, backoff), Math.Clamp(reply?.RetryAfterSeconds ?? 0, 0, 86_400)));
        if (_retries.CloudFailures == 1)
            logger.LogWarning("Roborock map is unavailable ({Reason})", reason);
    }

    private static bool IsReadFailure(Exception error) => error is IOException or JsonException or
        OperationCanceledException or InvalidOperationException or Win32Exception or UnauthorizedAccessException;

    public async ValueTask DisposeAsync()
    {
        if (_mapFetch is not null)
            await _mapFetch;
        if (_historyFetch is not null)
            await _historyFetch;
        if (_historyHelper is not null)
            await _historyHelper.DisposeAsync();
        if (_cloud is not null)
            await _cloud.DisposeAsync();
        if (_lan is not null)
            await _lan.DisposeAsync();
    }
}

internal sealed class RoborockMapRetries
{
    internal int ReferenceFailures { get; private set; }
    internal int CloudFailures { get; private set; }

    // The S5 may answer "retry" or time out while preparing a map. Try again
    // on the next status poll without consuming the cloud retry budget.
    internal TimeSpan ReferenceFailed(int pollSeconds, int? retryAfter = null)
    {
        ReferenceFailures = Math.Min(5, ReferenceFailures + 1);
        var seconds = Math.Min(30, pollSeconds * (1 << (ReferenceFailures - 1)));
        return TimeSpan.FromSeconds(Math.Max(seconds, Math.Clamp(retryAfter ?? 0, 0, 86_400)));
    }

    internal double CloudFailed(TimeSpan interval)
    {
        ReferenceFailures = 0;
        CloudFailures = Math.Min(5, CloudFailures + 1);
        return Math.Max(60, interval.TotalSeconds) * (1 << CloudFailures);
    }

    internal void Reset() => ReferenceFailures = CloudFailures = 0;
}

internal sealed class RoborockOptions : OperationsSourceOptions
{
    public string PythonPath { get; set; } = "";
    public int IdleIntervalSeconds { get; set; } = 20;
    public bool MapEnabled { get; set; } = true;
    public int MapIntervalSeconds { get; set; } = 90;
    public Dictionary<int, string> RoomNames { get; set; } = [];
    public RoborockRoomZone[] RoomZones { get; set; } = [];

    internal RoborockMapGeometry? LabelRoom(RoborockMapGeometry? geometry)
    {
        if (geometry is null)
            return null;

        var point = geometry.Robot;
        var zone = RoomZones.FirstOrDefault(z => !string.IsNullOrWhiteSpace(z.Name)
            && point.X >= z.X && point.X < z.X + z.Width
            && point.Y >= z.Y && point.Y < z.Y + z.Height);
        var label = zone?.Name.Trim();
        if (label is null && geometry.RoomId is int id)
            label = RoomNames.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name.Trim() : $"Room {id}";
        return geometry with { RoomLabel = label };
    }
}

internal sealed record RoborockRoomZone(string Name, double X, double Y, double Width, double Height);
