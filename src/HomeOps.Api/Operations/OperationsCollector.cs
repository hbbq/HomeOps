using System.Collections.Concurrent;

namespace HomeOps.Api.Operations;

internal sealed class OperationsCollector(
    IEnumerable<IOperationsSource> sources,
    TimeProvider clock,
    ILogger<OperationsCollector> logger,
    OperationsActivity? activity = null) : BackgroundService
{
    private readonly IOperationsSource[] _sources = sources.ToArray();
    private readonly ConcurrentDictionary<string, StoredReading> _readings = new();

    internal OperationsSnapshot Snapshot() => Snapshot(false);

    internal OperationsSnapshot OverviewSnapshot() => Snapshot(true);

    private OperationsSnapshot Snapshot(bool overview)
    {
        var now = clock.GetUtcNow();
        return new(now, _sources.ToDictionary(source => source.Key, source =>
        {
            var entry = _readings.GetValueOrDefault(source.Key) ?? new StoredReading();
            var reading = entry.Reading;
            var observedAt = reading?.ObservedAt;
            var freshness = observedAt is null ? "unknown" :
                reading!.IsStale || now - observedAt > TimeSpan.FromSeconds(Math.Max(1, source.Options.StaleAfterSeconds))
                    ? "stale" : "fresh";

            var status = overview && !source.Options.Enabled ? "disabled" :
                reading?.NotConfigured == true ? "notConfigured" :
                entry.Availability == "offline" ? "offline" :
                reading?.Data is null || observedAt is null ? "unknown" :
                freshness == "stale" ? "stale" : "ready";

            var data = reading?.Data;
            if (overview && data is HomeOperationsData home)
            {
                data = home with { Measurements = home.OverviewMeasurements };
            }
            else if (!overview && data is WakaTimeData waka)
            {
                data = waka with { ProjectBreakdown = null, ProjectBreakdownComplete = null };
            }

            return new OperationsSourceSnapshot(status, entry.Availability, freshness, entry.LastAttemptAt,
                entry.LastSuccessAt, observedAt, entry.LastChangeAt, data);
        }), (overview ? activity?.LatestOverview(now) : activity?.Latest(now)) ?? []);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_sources.Where(source => source.Options.Enabled).Select(source => RunAsync(source, stoppingToken)));

    private async Task RunAsync(IOperationsSource source, CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Clamp(source.Options.IntervalSeconds, 1, 86_400));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RefreshAsync(source, stoppingToken);
                await Task.Delay(delay, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // One polling loop owns each key. A complete immutable entry replaces the previous entry.
    internal async Task RefreshAsync(IOperationsSource source, CancellationToken stoppingToken)
    {
        var previous = _readings.GetValueOrDefault(source.Key) ?? new StoredReading();
        var attemptedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(source.Options.TimeoutSeconds, 1, 120)));

        try
        {
            var reading = await source.ReadAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            if (reading.ObservedAt > now.AddMinutes(2) || reading.SucceededAt > now.AddMinutes(2))
            {
                throw new InvalidDataException("The source returned a future observation or retrieval time.");
            }

            if (reading.NotConfigured)
            {
                _readings[source.Key] = new StoredReading(Reading: new OperationsReading(null, null, NotConfigured: true));
                activity?.Observe(source.Key, "unknown", now, null, null);
                return;
            }

            var lastSuccess = reading.SucceededAt ?? (reading.IsStale ? previous.LastSuccessAt : now);
            var changed = reading.ChangeKey is not null && previous.ChangeKey is not null &&
                !string.Equals(reading.ChangeKey, previous.ChangeKey, StringComparison.Ordinal);
            var next = new StoredReading(reading.IsStale ? "offline" : "online", attemptedAt, lastSuccess,
                changed ? now : previous.LastChangeAt, reading.ChangeKey ?? previous.ChangeKey, reading);
            _readings[source.Key] = next;
            var decisions = !reading.IsStale && reading.ObservedAt is { } timestamp &&
                now - timestamp <= TimeSpan.FromSeconds(Math.Max(1, source.Options.StaleAfterSeconds))
                ? (reading.Data as AgentControllerData)?.DecisionItems : null;
            activity?.Observe(source.Key, next.Availability, now, reading.Events, reading.HealthSignals, decisions);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _readings[source.Key] = previous with { Availability = "offline", LastAttemptAt = attemptedAt };
            activity?.Observe(source.Key, "offline", clock.GetUtcNow(), null, null);
            if (previous.Availability != "offline")
            {
                logger.LogWarning("Operations Center source {Source} is unavailable ({FailureType})",
                    source.Key, exception.GetType().Name);
            }
        }
    }

    private sealed record StoredReading(
        string Availability = "unknown",
        DateTimeOffset? LastAttemptAt = null,
        DateTimeOffset? LastSuccessAt = null,
        DateTimeOffset? LastChangeAt = null,
        string? ChangeKey = null,
        OperationsReading? Reading = null);
}
