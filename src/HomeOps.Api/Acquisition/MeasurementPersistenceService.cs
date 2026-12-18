using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

public sealed class MeasurementPersistenceService(
    IDbContextFactory<HomeOpsDbContext> dbContextFactory,
    IOptions<SmartThingsOptions> options,
    MotionHoldScheduleSignal scheduleSignal,
    TimeProvider timeProvider)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _motionHold = TimeSpan.FromSeconds(options.Value.MotionHoldSeconds);
    private readonly decimal _temperatureDeadbandCelsius = options.Value.TemperatureDeadbandCelsius;
    private readonly Dictionary<int, DateTimeOffset> _localTimestamps = [];

    internal async Task<string> PersistLocalSmartThingsAsync(
        SmartThingsStreamEvent item,
        Dictionary<int, decimal> sessionContacts,
        CancellationToken cancellationToken)
    {
        if (item.DeviceId is not { } deviceId || string.IsNullOrEmpty(item.PointKey))
            return "unmapped";

        await _gate.WaitAsync(cancellationToken);
        var scheduleChanged = false;
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var normalizedId = deviceId.ToString("D").ToUpperInvariant();
            var candidates = await db.MeasurementPoints
                .Include(point => point.Device)
                .Include(point => point.MotionHold)
                .Where(point => point.Device.Source == "smartthings" && point.Key == item.PointKey &&
                    point.Device.SourceDeviceId.ToUpper() == normalizedId)
                .ToListAsync(cancellationToken);
            var matches = candidates.Where(point => point.Key == item.PointKey && point.Device.Source == "smartthings" &&
                Guid.TryParseExact(point.Device.SourceDeviceId, "D", out var sourceId) && sourceId == deviceId).ToArray();
            if (matches is not [var mapped])
                return "unmapped";

            var timestamp = item.ReportedAt ?? item.At;
            if (item.Value is not { } reportedValue || timestamp == default ||
                item.At == default || timestamp - item.At > TimeSpan.FromMinutes(2) ||
                !HasCompatibleUnit(mapped, item.Unit))
                return "invalid";

            var isContact = mapped.Key.EndsWith("/contactSensor/contact", StringComparison.Ordinal);
            var isMotion = mapped.Key.EndsWith("/motionSensor/motion", StringComparison.Ordinal);
            var value = decimal.Round(reportedValue, 4, MidpointRounding.AwayFromZero);
            if (value is >= 100_000_000_000_000m or <= -100_000_000_000_000m ||
                (isContact || isMotion || mapped.Kind == "boolean") && reportedValue is not (0m or 1m))
                return "invalid";

            var previousRaw = await db.Measurements
                .Where(measurement => measurement.MeasurementPointId == mapped.Id)
                .OrderByDescending(measurement => measurement.Timestamp)
                .ThenByDescending(measurement => measurement.Id)
                .Select(measurement => new LatestMeasurement(measurement.Value, measurement.Timestamp))
                .FirstOrDefaultAsync(cancellationToken);
            if (timestamp <= previousRaw?.Timestamp ||
                _localTimestamps.TryGetValue(mapped.Id, out var latestLocal) && timestamp <= latestLocal)
                return "stale";

            var sample = new MeasurementSample(mapped.Device.Source, mapped.Device.SourceDeviceId,
                mapped.Device.Name, mapped.Key, mapped.Name, mapped.Kind, mapped.Unit, value, timestamp);
            var latestExposed = new Dictionary<string, LatestMeasurement?>(StringComparer.Ordinal);
            var previousExposed = await GetLatestExposedAsync(mapped.Key, mapped, latestExposed, db, cancellationToken);
            if (!isMotion && timestamp <= previousExposed?.Timestamp)
                return "stale";

            var shouldStoreRaw = previousRaw?.Value != value;
            if (shouldStoreRaw)
                mapped.Measurements.Add(new Measurement { Value = value, Timestamp = timestamp });

            var notifySchedule = (isMotion || previousExposed?.Value != value) &&
                ApplyExposure(mapped, sample, previousExposed, shouldStoreRaw, timeProvider.GetUtcNow(), latestExposed);
            if (isContact && sessionContacts.TryGetValue(mapped.Id, out var prior) && prior != value)
            {
                if (value == 1m && (mapped.LastOpened is null || timestamp > mapped.LastOpened))
                    mapped.LastOpened = timestamp;
                if (value == 0m && (mapped.LastClosed is null || timestamp > mapped.LastClosed))
                    mapped.LastClosed = timestamp;
            }

            await db.SaveChangesAsync(cancellationToken);
            scheduleChanged = notifySchedule;
            _localTimestamps[mapped.Id] = timestamp;
            if (isContact)
                sessionContacts[mapped.Id] = value;
            return "stored";
        }
        finally
        {
            _gate.Release();
            if (scheduleChanged)
                scheduleSignal.Notify();
        }
    }

    private static bool HasCompatibleUnit(MeasurementPoint point, string? incoming)
    {
        if (string.IsNullOrEmpty(incoming) || point.Unit == incoming)
            return true;

        return point.Kind == "temperature" && point.Unit is { } stored &&
            string.Equals(stored.TrimStart('°'), incoming.TrimStart('°'), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<int> PersistAsync(
        IReadOnlyCollection<MeasurementSample> samples,
        CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return 0;
        }

        await _gate.WaitAsync(cancellationToken);
        var scheduleChanged = false;
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var storedCount = 0;
            var observedAt = timeProvider.GetUtcNow();

            foreach (var deviceSamples in samples.GroupBy(x => new { x.Source, x.DeviceId }))
            {
                var first = deviceSamples.First();
                var device = await db.Devices
                    .Include(x => x.MeasurementPoints)
                    .ThenInclude(x => x.MotionHold)
                    .SingleOrDefaultAsync(
                        x => x.Source == first.Source && x.SourceDeviceId == first.DeviceId,
                        cancellationToken);

                if (device is null)
                {
                    device = new Device
                    {
                        Source = first.Source,
                        SourceDeviceId = first.DeviceId,
                        Name = first.DeviceName
                    };
                    db.Devices.Add(device);
                }
                else
                {
                    device.Name = first.DeviceName;
                }

                var latestRaw = new Dictionary<string, LatestMeasurement?>(StringComparer.Ordinal);
                var latestExposed = new Dictionary<string, LatestMeasurement?>(StringComparer.Ordinal);
                var timestampsInBatch = new Dictionary<string, HashSet<DateTimeOffset>>(StringComparer.Ordinal);

                foreach (var sample in deviceSamples)
                {
                    var point = device.MeasurementPoints.SingleOrDefault(x => x.Key == sample.PointKey);
                    if (point is null)
                    {
                        point = new MeasurementPoint
                        {
                            Key = sample.PointKey,
                            Name = sample.PointName,
                            Kind = sample.Kind,
                            Unit = sample.Unit
                        };
                        device.MeasurementPoints.Add(point);
                        if (sample.Source == "smartthings" && sample.PointKey.EndsWith("/contactSensor/contact", StringComparison.Ordinal))
                        {
                            // A newly discovered component needs its own historical bootstrap.
                            device.ContactHistoryCheckedAt = null;
                            device.ContactHistoryNextPage = null;
                            device.ContactHistoryScanStartedAt = null;
                        }
                    }
                    else
                    {
                        point.Name = sample.PointName;
                        point.Kind = sample.Kind;
                        point.Unit = sample.Unit;
                    }

                    // History metadata is independent of the polled state and its timestamp.
                    // Save progress and maxima in the same transaction as this sample batch.
                    if (sample.Source == "smartthings" &&
                        sample.PointKey.EndsWith("/contactSensor/contact", StringComparison.Ordinal) &&
                        sample.ContactHistory is { } history)
                    {
                        if (history.LastOpened is { } opened &&
                            (point.LastOpened is null || opened > point.LastOpened))
                            point.LastOpened = opened;
                        if (history.LastClosed is { } closed &&
                            (point.LastClosed is null || closed > point.LastClosed))
                            point.LastClosed = closed;
                        device.ContactHistoryCheckedAt = history.Progress.CheckedAt;
                        device.ContactHistoryNextPage = history.Progress.NextPage;
                        device.ContactHistoryScanStartedAt = history.Progress.ScanStartedAt;
                    }

                    var previousRaw = await GetLatestRawAsync(
                        sample.PointKey,
                        point,
                        latestRaw,
                        db,
                        cancellationToken);
                    var shouldStoreRaw = sample.StoreForEachTimestamp
                        ? await HasNewTimestampAsync(point, sample, timestampsInBatch, db, cancellationToken)
                        : previousRaw?.Value != sample.Value;

                    if (shouldStoreRaw)
                    {
                        point.Measurements.Add(new Measurement { Value = sample.Value, Timestamp = sample.Timestamp });
                        latestRaw[sample.PointKey] = new LatestMeasurement(sample.Value, sample.Timestamp);
                        storedCount++;
                    }

                    var previousExposed = await GetLatestExposedAsync(
                        sample.PointKey,
                        point,
                        latestExposed,
                        db,
                        cancellationToken);
                    scheduleChanged |= ApplyExposure(point, sample, previousExposed, shouldStoreRaw, observedAt, latestExposed);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return storedCount;
        }
        finally
        {
            _gate.Release();
            if (scheduleChanged)
            {
                scheduleSignal.Notify();
            }
        }
    }

    public async Task<DateTimeOffset?> ExpireMotionHoldsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            var motionPointsMissingHolds = await db.MeasurementPoints
                .Where(point =>
                    point.Device.Source == "smartthings" &&
                    point.Key.EndsWith("/motionSensor/motion") &&
                    point.MotionHold == null &&
                    point.ExposedMeasurements
                        .OrderByDescending(x => x.Id)
                        .Select(x => x.Value)
                        .FirstOrDefault() == 1m)
                .Select(point => point.Id)
                .ToListAsync(cancellationToken);

            foreach (var pointId in motionPointsMissingHolds)
            {
                db.MotionHolds.Add(new MotionHold
                {
                    MeasurementPointId = pointId,
                    DueAt = now + _motionHold
                });
            }

            if (motionPointsMissingHolds.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            var dueHolds = await db.MotionHolds
                .Include(x => x.MeasurementPoint)
                .Where(x => x.DueAt <= now)
                .ToListAsync(cancellationToken);

            foreach (var hold in dueHolds)
            {
                var latest = await db.ExposedMeasurements
                    .Where(x => x.MeasurementPointId == hold.MeasurementPointId)
                    .OrderByDescending(x => x.Id)
                    .Select(x => (decimal?)x.Value)
                    .FirstOrDefaultAsync(cancellationToken);
                if (latest == 1m)
                {
                    db.ExposedMeasurements.Add(new ExposedMeasurement
                    {
                        MeasurementPointId = hold.MeasurementPointId,
                        Value = 0m,
                        Timestamp = now
                    });
                }

                db.MotionHolds.Remove(hold);
            }

            if (dueHolds.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return await db.MotionHolds
                .OrderBy(x => x.DueAt)
                .Select(x => (DateTimeOffset?)x.DueAt)
                .FirstOrDefaultAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool ApplyExposure(
        MeasurementPoint point,
        MeasurementSample sample,
        LatestMeasurement? previous,
        bool shouldStoreRaw,
        DateTimeOffset observedAt,
        IDictionary<string, LatestMeasurement?> latestExposed)
    {
        // A provider timestamp can precede a synthetic inactive motion publication.
        if (SmartThingsStabilizationPolicy.IsMotion(sample))
            return ApplyMotion(point, sample, previous, observedAt, latestExposed);

        if ((previous is null || sample.Timestamp >= previous.Timestamp) &&
            (sample.StoreForEachTimestamp ? shouldStoreRaw : ShouldExpose(sample, previous)))
            AddExposed(point, sample.Value, sample.Timestamp, latestExposed);
        return false;
    }

    private bool ApplyMotion(
        MeasurementPoint point,
        MeasurementSample sample,
        LatestMeasurement? previous,
        DateTimeOffset observedAt,
        IDictionary<string, LatestMeasurement?> latestExposed)
    {
        if (sample.Value == 1m)
        {
            if (SmartThingsStabilizationPolicy.ShouldExposeMotionImmediately(previous?.Value, sample.Value))
            {
                AddExposed(point, 1m, sample.Timestamp, latestExposed);
            }

            if (point.MotionHold is null)
            {
                point.MotionHold = new MotionHold();
            }

            point.MotionHold.DueAt = SmartThingsStabilizationPolicy.GetMotionHoldDueAt(observedAt, _motionHold);
            return true;
        }

        if (previous?.Value is null or 0m)
        {
            if (SmartThingsStabilizationPolicy.ShouldExposeMotionImmediately(previous?.Value, sample.Value))
            {
                AddExposed(point, 0m, sample.Timestamp, latestExposed);
            }

            if (point.MotionHold is not null)
            {
                point.MotionHold = null;
            }
        }

        return false;
    }

    private bool ShouldExpose(MeasurementSample sample, LatestMeasurement? previous)
    {
        if (previous is null)
        {
            return true;
        }

        if (SmartThingsStabilizationPolicy.IsTemperature(sample))
        {
            return SmartThingsStabilizationPolicy.CrossesTemperatureDeadband(
                sample.Value,
                previous.Value,
                sample.Unit,
                _temperatureDeadbandCelsius);
        }

        return sample.Value != previous.Value;
    }

    private static void AddExposed(
        MeasurementPoint point,
        decimal value,
        DateTimeOffset timestamp,
        IDictionary<string, LatestMeasurement?> latestExposed)
    {
        point.ExposedMeasurements.Add(new ExposedMeasurement { Value = value, Timestamp = timestamp });
        latestExposed[point.Key] = new LatestMeasurement(value, timestamp);
    }

    private static async Task<LatestMeasurement?> GetLatestRawAsync(
        string pointKey,
        MeasurementPoint point,
        IDictionary<string, LatestMeasurement?> cache,
        HomeOpsDbContext db,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(pointKey, out var cached))
        {
            return cached;
        }

        LatestMeasurement? latest = null;
        if (point.Id != 0)
        {
            latest = await db.Measurements
                .Where(x => x.MeasurementPointId == point.Id)
                .OrderByDescending(x => x.Id)
                .Select(x => new LatestMeasurement(x.Value, x.Timestamp))
                .FirstOrDefaultAsync(cancellationToken);
        }

        cache.Add(pointKey, latest);
        return latest;
    }

    private static async Task<LatestMeasurement?> GetLatestExposedAsync(
        string pointKey,
        MeasurementPoint point,
        IDictionary<string, LatestMeasurement?> cache,
        HomeOpsDbContext db,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(pointKey, out var cached))
        {
            return cached;
        }

        var latest = point.Id == 0
            ? null
            : await db.ExposedMeasurements
                .Where(x => x.MeasurementPointId == point.Id)
                .OrderByDescending(x => x.Id)
                .Select(x => new LatestMeasurement(x.Value, x.Timestamp))
                .FirstOrDefaultAsync(cancellationToken);

        cache.Add(pointKey, latest);
        return latest;
    }

    private static async Task<bool> HasNewTimestampAsync(
        MeasurementPoint point,
        MeasurementSample sample,
        IDictionary<string, HashSet<DateTimeOffset>> timestampsInBatch,
        HomeOpsDbContext db,
        CancellationToken cancellationToken)
    {
        if (!timestampsInBatch.TryGetValue(sample.PointKey, out var timestamps))
        {
            timestamps = [];
            timestampsInBatch.Add(sample.PointKey, timestamps);
        }

        if (!timestamps.Add(sample.Timestamp))
        {
            return false;
        }

        return point.Id == 0 || !await db.Measurements.AnyAsync(
            x => x.MeasurementPointId == point.Id && x.Timestamp == sample.Timestamp,
            cancellationToken);
    }

    private sealed record LatestMeasurement(decimal Value, DateTimeOffset Timestamp);
}
