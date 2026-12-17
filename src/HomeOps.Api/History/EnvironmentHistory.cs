using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.History;

public static class EnvironmentHistory
{
    public const int MaxWindowDays = 31;
    public const int MaxRows = 200_000;

    public static async Task<EnvironmentHistoryResult> ReadAsync(
        HomeOpsDbContext db, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (end <= start || end - start > TimeSpan.FromDays(MaxWindowDays))
            throw new ArgumentOutOfRangeException(nameof(end), "History requires a positive window of at most 31 days.");

        start = start.ToUniversalTime();
        end = end.ToUniversalTime();
        var firstDay = DateOnly.FromDateTime(start.UtcDateTime);
        var lastDay = DateOnly.FromDateTime(end.AddTicks(-1).UtcDateTime);
        var dayCount = lastDay.DayNumber - firstDay.DayNumber + 1;
        var indoorTemperature = new Metric("indoor-temperature", "°C", dayCount);
        var outdoorTemperature = new Metric("outdoor-temperature", "°C", dayCount);
        var precipitation = new Metric("precipitation", "mm", dayCount);
        var weatherCondition = new Metric("weather-condition", null, dayCount, collected: false);
        var humidity = new Metric("outdoor-humidity", "%", dayCount);
        var pressure = new Metric("air-pressure-sea-level", "hPa", dayCount);
        var windSpeed = new Metric("wind-speed", "m/s", dayCount);
        var power = new Metric("power", "W", dayCount);
        var energy = new Metric("energy", "kWh", dayCount);
        Metric[] metrics = [indoorTemperature, outdoorTemperature, precipitation, weatherCondition,
            humidity, pressure, windSpeed, power, energy];

        var rows = db.Measurements.AsNoTracking()
            .Where(sample => sample.Timestamp >= start && sample.Timestamp < end &&
                sample.MeasurementPoint.Device.IsEnabled)
            .Where(sample =>
                (sample.MeasurementPoint.Device.Source == "smartthings" &&
                    (sample.MeasurementPoint.Kind == "temperature" || sample.MeasurementPoint.Kind == "power" ||
                     sample.MeasurementPoint.Kind == "energy")) ||
                (sample.MeasurementPoint.Device.Source == "smhi" &&
                    (sample.MeasurementPoint.Kind == "temperature" || sample.MeasurementPoint.Kind == "humidity" ||
                     sample.MeasurementPoint.Kind == "pressure" || sample.MeasurementPoint.Kind == "wind-speed" ||
                     sample.MeasurementPoint.Kind == "precipitation")))
            .OrderBy(sample => sample.MeasurementPointId)
            .ThenBy(sample => sample.Timestamp)
            .ThenBy(sample => sample.Id)
            .Take(MaxRows + 1)
            .Select(sample => new
            {
                sample.MeasurementPointId,
                Source = sample.MeasurementPoint.Device.Source,
                sample.MeasurementPoint.Key,
                sample.MeasurementPoint.Kind,
                sample.MeasurementPoint.Unit,
                sample.Timestamp,
                sample.Value
            });

        CounterReading? pending = null;
        CounterReading? previous = null;
        var scanned = 0;
        var truncated = false;
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (scanned == MaxRows)
            {
                truncated = true;
                break;
            }

            scanned++;
            Metric? metric = (row.Source, row.Kind, row.Unit) switch
            {
                ("smartthings", "temperature", "C" or "°C" or "F" or "°F")
                    when row.Key.EndsWith("/temperatureMeasurement/temperature", StringComparison.Ordinal) => indoorTemperature,
                ("smartthings", "power", "W" or "kW")
                    when row.Key.EndsWith("/powerMeter/power", StringComparison.Ordinal) => power,
                ("smartthings", "energy", "kWh" or "Wh")
                    when row.Key.EndsWith("/energyMeter/energy", StringComparison.Ordinal) => energy,
                ("smhi", "temperature", "°C") when row.Key == "temperature" => outdoorTemperature,
                ("smhi", "humidity", "%") when row.Key == "relative-humidity" => humidity,
                ("smhi", "pressure", "hPa") when row.Key == "air-pressure-sea-level" => pressure,
                ("smhi", "wind-speed", "m/s") when row.Key == "wind-speed" => windSpeed,
                ("smhi", "precipitation", "mm") when row.Key == "precipitation" && row.Value >= 0 => precipitation,
                _ => null
            };
            if (metric is null)
                continue;

            var value = row.Unit switch
            {
                "F" or "°F" => (row.Value - 32m) * 5m / 9m,
                "kW" => row.Value * 1000m,
                "Wh" => row.Value / 1000m,
                _ => row.Value
            };
            var timestamp = row.Timestamp.ToUniversalTime();
            var day = DateOnly.FromDateTime(timestamp.UtcDateTime).DayNumber - firstDay.DayNumber;
            if (metric != energy || value >= 0)
            {
                var precipitationPoint = metric == precipitation ? row.MeasurementPointId : (int?)null;
                metric.Window.Add(value, timestamp, precipitationPoint);
                metric.Days[day].Add(value, timestamp, precipitationPoint);
            }

            if (metric != energy)
                continue;

            if (pending is { } current && current.PointId == row.MeasurementPointId && current.Timestamp == row.Timestamp)
            {
                if (current.Value != value)
                    pending = current with { Conflicted = true };
                continue;
            }

            FlushCounterReading();
            pending = new CounterReading(row.MeasurementPointId, row.Timestamp, day, value, Conflicted: value < 0);
        }

        if (!truncated)
            FlushCounterReading();

        return new EnvironmentHistoryResult(start, end, truncated, metrics.Select(metric => new EnvironmentHistoryMetric(
            metric.Name,
            metric.Unit,
            !metric.Collected ? "not-collected" : metric.Window.Count == 0 ? "no-observations" : "observed",
            metric.Window.Summarize(),
            metric.Collected
                ? metric.Days.Select((day, index) => new EnvironmentHistoryDay(
                    firstDay.AddDays(index), day.Summarize())).ToArray()
                : [])).ToArray());

        void FlushCounterReading()
        {
            if (pending is not { Conflicted: false } reading)
            {
                previous = null;
                return;
            }

            if (previous is { } prior && prior.PointId == reading.PointId && prior.Value <= reading.Value)
            {
                var increase = reading.Value - prior.Value;
                energy.Window.AddCounterIncrease(increase);
                if (prior.Day == reading.Day)
                    energy.Days[reading.Day].AddCounterIncrease(increase);
            }

            previous = reading;
        }
    }

    private sealed class Metric(string name, string? unit, int dayCount, bool collected = true)
    {
        public string Name { get; } = name;
        public string? Unit { get; } = unit;
        public bool Collected { get; } = collected;
        public Accumulator Window { get; } = new();
        public Accumulator[] Days { get; } = Enumerable.Range(0, dayCount).Select(_ => new Accumulator()).ToArray();
    }

    private sealed record CounterReading(
        int PointId, DateTimeOffset Timestamp, int Day, decimal Value, bool Conflicted = false);

    private sealed class Accumulator
    {
        private decimal _sum;
        private decimal _min;
        private decimal _max;
        private decimal _counterIncrease;
        private long _counterIntervals;
        private int? _firstPrecipitationPoint;
        private bool _mixedPrecipitationPoints;
        private DateTimeOffset? _firstObservedAt;
        private DateTimeOffset? _lastObservedAt;

        public long Count { get; private set; }

        public void Add(decimal value, DateTimeOffset timestamp, int? precipitationPoint)
        {
            _min = Count == 0 ? value : Math.Min(_min, value);
            _max = Count == 0 ? value : Math.Max(_max, value);
            _sum += value;
            Count++;
            if (_firstObservedAt is null || timestamp < _firstObservedAt)
                _firstObservedAt = timestamp;
            if (_lastObservedAt is null || timestamp > _lastObservedAt)
                _lastObservedAt = timestamp;
            if (precipitationPoint.HasValue)
            {
                _firstPrecipitationPoint ??= precipitationPoint;
                _mixedPrecipitationPoints |= _firstPrecipitationPoint != precipitationPoint;
            }
        }

        public void AddCounterIncrease(decimal increase)
        {
            _counterIncrease += increase;
            _counterIntervals++;
        }

        public EnvironmentHistorySummary Summarize() => new(
            Count, Count == 0 ? null : _min, Count == 0 ? null : _max, Count == 0 ? null : _sum / Count,
            _counterIntervals == 0 ? null : _counterIncrease, _counterIntervals,
            _firstPrecipitationPoint.HasValue && !_mixedPrecipitationPoints ? _sum : null,
            _firstObservedAt, _lastObservedAt);
    }
}

public sealed record EnvironmentHistoryResult(
    DateTimeOffset Start, DateTimeOffset End, bool Truncated, IReadOnlyList<EnvironmentHistoryMetric> Metrics);

public sealed record EnvironmentHistoryMetric(
    string Metric, string? Unit, string Status, EnvironmentHistorySummary Summary, IReadOnlyList<EnvironmentHistoryDay> Days);

public sealed record EnvironmentHistoryDay(DateOnly Day, EnvironmentHistorySummary Summary);

public sealed record EnvironmentHistorySummary(
    long SampleCount, decimal? Minimum, decimal? Maximum, decimal? Average,
    decimal? ObservedCounterIncrease, long CounterIntervals, decimal? ObservedPrecipitationTotal,
    DateTimeOffset? FirstObservedAt, DateTimeOffset? LastObservedAt);
