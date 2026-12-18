using System.Text.Json.Serialization;
using HomeOps.Api.Acquisition;
using HomeOps.Api.Data;
using HomeOps.Api.Forecast;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class HomeOperationsSourceOptions : OperationsSourceOptions
{
    public int[] PointIds { get; set; } = [];
}

internal sealed class HomeOperationsSource(
    IDbContextFactory<HomeOpsDbContext> contextFactory,
    IOptions<OperationsOptions> configuration,
    TimeProvider clock,
    AcquisitionHealthMonitor health,
    IOptions<SmartThingsOptions> smartThings) : IOperationsSource
{
    private static readonly string[] OtherKinds = ["humidity", "battery", "power", "energy"];
    private const int MaxTemperatures = 6;
    private const int MaxOtherMeasurements = 12;
    private const int MaxHistoryRows = 3000;
    private const int MaxTrendSamples = 48;

    public string Key => "home";
    public OperationsSourceOptions Options => configuration.Value.Home;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var staleBefore = now.AddSeconds(-Math.Max(1, Options.StaleAfterSeconds));
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var points = db.MeasurementPoints.AsNoTracking()
            .Where(point => point.Device.IsEnabled && point.Device.Source == "smartthings" &&
                point.ExposedMeasurements.Any());
        var pointIds = configuration.Value.Home.PointIds;
        if (pointIds.Length > 0)
        {
            points = points.Where(point => pointIds.Contains(point.Id));
        }

        var temperaturePoints = points.Where(point => point.Kind == "temperature")
            .OrderBy(point => point.Device.Name)
            .ThenBy(point => point.Name)
            .ThenBy(point => point.Id);
        var otherPoints = points.Where(point => OtherKinds.Contains(point.Kind))
            .OrderBy(point => point.Kind)
            .ThenBy(point => point.Device.Name)
            .ThenBy(point => point.Name)
            .ThenBy(point => point.Id);
        var temperatures = await OperationsMeasurements.Latest(temperaturePoints).ToArrayAsync(cancellationToken);
        var otherMeasurements = await OperationsMeasurements.Latest(otherPoints).ToArrayAsync(cancellationToken);

        var telemetry = health.Get("smartthings");
        var deadband = smartThings.Value.TemperatureDeadbandCelsius;
        var rooms = new List<OperationsMeasurement>(temperatures.Length);
        foreach (var point in temperatures)
        {
            var history = await ReadTrendAsync(db, point.PointId, now, cancellationToken);
            rooms.Add(OperationsMeasurements.ToDisplay(point, staleBefore, LastPublishedChange(point), history,
                telemetry, deadband));
        }

        var others = otherMeasurements.Select(point =>
            OperationsMeasurements.ToDisplay(point, staleBefore, LastPublishedChange(point), health: telemetry,
                temperatureDeadband: deadband)).ToArray();
        OperationsMeasurement[] legacy = [.. rooms.Take(MaxTemperatures), .. others.Take(MaxOtherMeasurements)];
        OperationsMeasurement[] overview =
        [
            .. rooms.Zip(temperatures, (reading, point) => reading with { DeviceId = point.LocalDeviceId }),
            .. others.Zip(otherMeasurements, (reading, point) => reading with { DeviceId = point.LocalDeviceId })
                .Where(point => point.Kind == "battery")
        ];
        return OperationsMeasurements.Reading(legacy, new HomeOperationsData(legacy) { OverviewMeasurements = overview },
            preferConfirmation: true);
    }

    private static DateTimeOffset? LastPublishedChange(StoredOperationsPoint point) =>
        point.PreviousSampleId.HasValue ? point.ObservedAt : null;

    private static async Task<IReadOnlyList<OperationsTrendSample>> ReadTrendAsync(
        HomeOpsDbContext db,
        int pointId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var since = now.AddHours(-24);
        var history = await db.Measurements.AsNoTracking()
            .Where(sample => sample.MeasurementPointId == pointId && sample.Timestamp >= since && sample.Timestamp <= now)
            .OrderByDescending(sample => sample.Timestamp)
            .ThenByDescending(sample => sample.Id)
            .Take(MaxHistoryRows)
            .Select(sample => new OperationsTrendSample(sample.Timestamp, sample.Value))
            .ToListAsync(cancellationToken);
        history.Reverse();

        if (history.Count <= MaxTrendSamples)
        {
            return history;
        }

        // Keep the two ends and sample actual observations between them.
        var sampled = new OperationsTrendSample[MaxTrendSamples];
        for (var index = 0; index < sampled.Length; index++)
        {
            sampled[index] = history[index * (history.Count - 1) / (sampled.Length - 1)];
        }

        return sampled;
    }
}

internal sealed class WeatherOperationsSource(
    IDbContextFactory<HomeOpsDbContext> contextFactory,
    IOptions<OperationsOptions> configuration,
    IOptions<SmhiWeatherOptions> weatherConfiguration,
    TimeProvider clock,
    AcquisitionHealthMonitor health) : IOperationsSource
{
    private static readonly string[] Kinds = ["temperature", "humidity", "pressure", "wind-speed"];

    public string Key => "weather";
    public OperationsSourceOptions Options => configuration.Value.Weather;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var stationId = weatherConfiguration.Value.StationId.Trim();
        if (stationId.Length == 0)
        {
            return new OperationsReading(null, null);
        }

        var staleBefore = clock.GetUtcNow().AddSeconds(-Math.Max(1, Options.StaleAfterSeconds));
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var stationPoints = db.MeasurementPoints.AsNoTracking()
            .Where(point => point.Device.IsEnabled && point.Device.Source == "smhi" &&
                point.Device.SourceDeviceId == stationId && Kinds.Contains(point.Kind) && point.ExposedMeasurements.Any())
            .OrderBy(point => point.Id);
        var points = await OperationsMeasurements.Latest(stationPoints).ToArrayAsync(cancellationToken);

        var telemetry = health.Get("smhi");
        var measurements = new List<OperationsMeasurement>(points.Length);
        foreach (var point in points)
        {
            var changedAt = await ReadLastChangeAsync(db, point, cancellationToken);
            measurements.Add(OperationsMeasurements.ToDisplay(point, staleBefore, changedAt, health: telemetry));
        }

        return OperationsMeasurements.Reading(measurements,
            new WeatherOperationsData(points.FirstOrDefault()?.DeviceName, measurements));
    }

    private static async Task<DateTimeOffset?> ReadLastChangeAsync(
        HomeOpsDbContext db,
        StoredOperationsPoint point,
        CancellationToken cancellationToken)
    {
        // Unlike SmartThings, SMHI publishes observations even when their value is unchanged.
        var samples = db.ExposedMeasurements.AsNoTracking()
            .Where(sample => sample.MeasurementPointId == point.PointId && sample.Id <= point.SampleId);
        var priorDifferentId = await samples.Where(sample => sample.Value != point.Value)
            .OrderByDescending(sample => sample.Id)
            .Select(sample => (long?)sample.Id)
            .FirstOrDefaultAsync(cancellationToken);

        return priorDifferentId.HasValue
            ? await samples.Where(sample => sample.Id > priorDifferentId.Value)
                .OrderBy(sample => sample.Id)
                .Select(sample => (DateTimeOffset?)sample.Timestamp)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
    }
}

internal sealed class ForecastOperationsSource(
    IServiceProvider services,
    IOptions<OperationsOptions> configuration,
    TimeProvider clock) : IOperationsSource
{
    public string Key => "forecast";
    public OperationsSourceOptions Options => configuration.Value.Forecast;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var service = services.GetService<SmhiForecastService>();
        if (service is null)
        {
            return new OperationsReading(null, null);
        }

        var forecast = await service.GetAsync(cancellationToken)
            ?? throw new IOException("The SMHI forecast is unavailable.");
        if (!forecast.Periods.Any(HasDisplayValue))
        {
            throw new InvalidDataException("The SMHI forecast contains no supported observations.");
        }

        var now = clock.GetUtcNow();
        var horizon = now.AddHours(12);
        var periods = forecast.Periods
            .Where(period => period.ValidTime >= now && period.ValidTime <= horizon && HasDisplayValue(period))
            .OrderBy(period => period.ValidTime)
            .Take(48)
            .Select(period => new OperationsForecastPeriod(period.ValidTime, period.IntervalParametersStartTime,
                period.TemperatureCelsius, period.PrecipitationAmountMillimeters, period.WindSpeedMetersPerSecond,
                period.WeatherSymbol))
            .ToArray();

        var issuedAt = forecast.CreatedTime ?? forecast.ReferenceTime;
        var data = periods.Length == 0 ? null : new ForecastOperationsData(issuedAt, forecast.RetrievedAt, periods);
        return new OperationsReading(data, issuedAt ?? forecast.RetrievedAt, IsStale: forecast.Stale,
            SucceededAt: forecast.RetrievedAt);
    }

    private static bool HasDisplayValue(ForecastPeriod period) =>
        period.TemperatureCelsius.HasValue || period.PrecipitationAmountMillimeters.HasValue ||
        period.WindSpeedMetersPerSecond.HasValue || period.WeatherSymbol.HasValue;
}

internal sealed record HomeOperationsData(IReadOnlyList<OperationsMeasurement> Measurements)
{
    [JsonIgnore]
    internal IReadOnlyList<OperationsMeasurement> OverviewMeasurements { get; init; } = Measurements;
}

internal sealed record WeatherOperationsData(string? StationName, IReadOnlyList<OperationsMeasurement> Measurements);

internal sealed record ForecastOperationsData(
    DateTimeOffset? IssuedAt, DateTimeOffset RetrievedAt, IReadOnlyList<OperationsForecastPeriod> Periods);

internal sealed record OperationsForecastPeriod(
    DateTimeOffset ValidTime,
    DateTimeOffset? IntervalParametersStartTime,
    double? TemperatureCelsius,
    double? PrecipitationAmountMillimeters,
    double? WindSpeedMetersPerSecond,
    int? WeatherSymbol);

internal sealed record OperationsTrendSample(DateTimeOffset Timestamp, decimal Value);

internal sealed record OperationsMeasurement(
    int PointId,
    string DeviceName,
    string PointName,
    string Kind,
    string? Unit,
    decimal Value,
    DateTimeOffset ObservedAt,
    DateTimeOffset? LastChangedAt,
    bool Stale,
    IReadOnlyList<OperationsTrendSample> History,
    DateTimeOffset? LastConfirmedAt,
    DateTimeOffset? LastSourceReportedAt,
    string ObservationStatus)
{
    [JsonIgnore]
    internal DateTimeOffset? AcquisitionAttemptAt { get; init; }

    // Only Overview measurements need to associate readings from the same device.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DeviceId { get; init; }
}

internal sealed record StoredOperationsPoint(
    int PointId, string DeviceId, string PointKey, string DeviceName, string PointName, string Kind, string? Unit,
    decimal Value, DateTimeOffset ObservedAt, long SampleId, long? PreviousSampleId, int? LocalDeviceId = null);

internal static class OperationsMeasurements
{
    public static IQueryable<StoredOperationsPoint> Latest(IQueryable<MeasurementPoint> points) =>
        points.Select(point => new StoredOperationsPoint(
            point.Id,
            point.Device.SourceDeviceId,
            point.Key,
            point.Device.Name,
            point.Name,
            point.Kind,
            point.Unit,
            point.ExposedMeasurements.OrderByDescending(sample => sample.Id).Select(sample => sample.Value).First(),
            point.ExposedMeasurements.OrderByDescending(sample => sample.Id).Select(sample => sample.Timestamp).First(),
            point.ExposedMeasurements.OrderByDescending(sample => sample.Id).Select(sample => sample.Id).First(),
            point.ExposedMeasurements.OrderByDescending(sample => sample.Id).Skip(1).Select(sample => (long?)sample.Id)
                .FirstOrDefault(),
            point.DeviceId));

    public static OperationsMeasurement ToDisplay(
        StoredOperationsPoint point,
        DateTimeOffset staleBefore,
        DateTimeOffset? lastChangedAt,
        IReadOnlyList<OperationsTrendSample>? history = null,
        AcquisitionHealth? health = null,
        decimal? temperatureDeadband = null)
    {
        var id = new MeasurementIdentity(point.DeviceId, point.PointKey);
        var observation = health?.Observations.GetValueOrDefault(id);
        var smartThings = temperatureDeadband is not null;
        var status = "unknown";
        var stale = point.ObservedAt < staleBefore;

        if (health is not null)
        {
            if (health.Returned.Contains(id) && observation is not null)
            {
                var matches = point.Value == observation.Value ||
                    point.Kind == "temperature" && smartThings &&
                    !SmartThingsStabilizationPolicy.CrossesTemperatureDeadband(observation.Value,
                        point.Value, point.Unit, temperatureDeadband!.Value);

                // A status read or a mapped stream event confirms the individual point.
                // Power and energy need a recent provider timestamp to represent a live rate or total.
                var freshnessTime = smartThings && point.Kind is not ("power" or "energy")
                    ? observation.ConfirmedAt : observation.SourceReportedAt;
                if (matches && freshnessTime is { } time)
                {
                    stale = time < staleBefore;
                    status = stale ? "provider-data-old" : "confirmed";
                }
                else
                {
                    stale = true;
                }
            }
            else
            {
                stale = true;
                status = health.Streaming
                    ? health.Status == "offline" ? "stream-disconnected" : "awaiting-event"
                    : smartThings
                    ? health.ListedDevices is { } listed && !listed.Contains(point.DeviceId)
                        ? "device-not-listed"
                        : health.ReadDevices?.Contains(point.DeviceId) == true ? "not-reported" : "read-failed"
                    : health.ReadPoints?.Contains(point.PointKey) == true ? "not-reported" : "read-failed";
            }
        }

        return new(point.PointId, point.DeviceName, point.PointName, point.Kind, point.Unit,
            point.Value, point.ObservedAt, lastChangedAt, stale, history ?? [], observation?.ConfirmedAt,
            observation?.SourceReportedAt ?? (!smartThings ? point.ObservedAt : null), status) { AcquisitionAttemptAt = health?.LastAttemptAt };
    }

    public static OperationsReading Reading(IReadOnlyList<OperationsMeasurement> measurements, object data,
        bool preferConfirmation = false)
    {
        if (measurements.Count == 0)
        {
            return new OperationsReading(null, null);
        }

        var changeKey = string.Join('|', measurements.OrderBy(point => point.PointId)
            .Select(point => FormattableString.Invariant($"{point.PointId}:{point.Value}")));
        var latest = measurements.Max(point => preferConfirmation && point.ObservationStatus == "confirmed"
            ? point.LastConfirmedAt ?? point.ObservedAt : point.ObservedAt);
        return new OperationsReading(data, latest, changeKey);
    }
}
