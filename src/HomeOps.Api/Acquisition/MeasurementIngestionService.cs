using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

public sealed class MeasurementIngestionService(
    IEnumerable<IMeasurementSource> sources,
    MeasurementPersistenceService persistence,
    IOptions<AcquisitionOptions> options,
    ILogger<MeasurementIngestionService> logger,
    AcquisitionHealthMonitor? health = null) : BackgroundService
{
    private readonly IReadOnlyCollection<IMeasurementSource> _sources = sources.ToArray();
    private readonly TimeSpan _defaultInterval = TimeSpan.FromSeconds(
        Math.Max(1, options.Value.IntervalSeconds));
    private readonly int _maxConcurrentSourceReads = Math.Clamp(
        options.Value.MaxConcurrentSourceReads,
        1,
        16);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextReads = _sources.ToDictionary(source => source, _ => DateTimeOffset.UtcNow);

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            var dueSources = nextReads
                .Where(x => x.Value <= now)
                .Select(x => x.Key)
                .ToArray();

            if (dueSources.Length == 0)
            {
                var delay = nextReads.Count == 0
                    ? _defaultInterval
                    : nextReads.Values.Min() - now;
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, stoppingToken);
                continue;
            }

            try
            {
                var reads = await ReadResultsAsync(dueSources, logger, stoppingToken, _maxConcurrentSourceReads);
                var persisted = false;
                try
                {
                    var samples = reads.SelectMany(read => read.Result.Samples).ToArray();
                    var storedCount = await persistence.PersistAsync(samples, stoppingToken);
                    persisted = true;
                    logger.LogInformation(
                        "Stored {MeasurementCount} new measurements from {SourceCount} sources",
                        storedCount,
                        dueSources.Length);
                }
                finally
                {
                    if (!stoppingToken.IsCancellationRequested && health is not null)
                    {
                        var clock = DateTimeOffset.UtcNow;
                        foreach (var read in reads)
                        {
                            if (read.SourceId is { } sourceId)
                            {
                                health.Record(sourceId, read.StartedAt, clock, read.Result, persisted);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Measurement acquisition failed. The next attempt will run after the configured interval");
            }

            var completedAt = DateTimeOffset.UtcNow;
            foreach (var source in dueSources)
            {
                var interval = source.PollingInterval ?? _defaultInterval;
                nextReads[source] = completedAt + (interval > TimeSpan.Zero ? interval : _defaultInterval);
            }
        }
    }

    internal static async Task<IReadOnlyCollection<MeasurementSample>> ReadSourcesAsync(
        IEnumerable<IMeasurementSource> sources,
        ILogger logger,
        CancellationToken cancellationToken,
        int maxConcurrency = 4) =>
        (await ReadResultsAsync(sources, logger, cancellationToken, maxConcurrency))
            .SelectMany(read => read.Result.Samples).ToArray();

    private static async Task<SourceRead[]> ReadResultsAsync(
        IEnumerable<IMeasurementSource> sources, ILogger logger, CancellationToken cancellationToken, int maxConcurrency)
    {
        using var concurrency = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 16));
        return await Task.WhenAll(sources.Select(ReadSourceAsync));

        async Task<SourceRead> ReadSourceAsync(IMeasurementSource source)
        {
            await concurrency.WaitAsync(cancellationToken);
            var startedAt = DateTimeOffset.UtcNow;
            var tracked = source as ITrackedMeasurementSource;
            try
            {
                var result = tracked is null
                    ? new AcquisitionReadResult(await source.ReadAsync(cancellationToken))
                    : await tracked.ReadTrackedAsync(cancellationToken);
                return new SourceRead(tracked?.SourceId, startedAt, result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Measurement acquisition from {MeasurementSource} failed",
                    source.GetType().Name);
                return new SourceRead(tracked?.SourceId, startedAt,
                    new AcquisitionReadResult([], FailedCount: 1, Fault: AcquisitionReadResult.Failure(exception)));
            }
            finally
            {
                concurrency.Release();
            }
        }
    }

    private sealed record SourceRead(string? SourceId, DateTimeOffset StartedAt, AcquisitionReadResult Result);
}
