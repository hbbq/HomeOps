using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomeOps.Api.Acquisition;
using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.History.Baselines;

internal static class WeatherBaselines
{
    private const int Days = 7;
    private const int MaxRows = 4096;
    private static readonly TimeSpan Freshness = TimeSpan.FromHours(2);
    private static readonly TimeSpan Slot = TimeSpan.FromMinutes(15);
    private static readonly Metric[] Metrics =
    [
        new("outdoor.temperature", "temperature", "temperature", "\u00B0C", true),
        new("outdoor.humidity", "relative-humidity", "humidity", "%", true),
        new("wind.speed", "wind-speed", "wind-speed", "m/s", false),
        new("pressure.seaLevel", "air-pressure-sea-level", "pressure", "hPa", false)
    ];

    internal static Input[] Missing() =>
        Metrics.Select(metric => Unavailable(metric, "missing", "sourceUnavailable")).ToArray();

    internal static async Task<Input[]> ReadAsync(HomeOpsDbContext db, SmhiWeatherOptions options,
        DateTimeOffset asOf, CancellationToken ct)
    {
        var station = options.StationId.Trim();
        if (!options.Enabled)
            return Metrics.Select(metric => Unavailable(metric, "missing", "sourceDisabled")).ToArray();
        if (station.Length == 0)
            return Metrics.Select(metric => Unavailable(metric, "missing", "stationNotConfigured")).ToArray();

        var keys = Metrics.Select(metric => metric.Key).ToArray();
        var points = await db.MeasurementPoints.AsNoTracking()
            .Where(point => point.Device.Source == "smhi" && point.Device.SourceDeviceId == station &&
                point.Device.IsEnabled && keys.Contains(point.Key))
            .OrderBy(point => point.Id).Take(Metrics.Length + 1)
            .Select(point => new { point.Id, point.Key, point.Kind, point.Unit, point.Device.Source, point.Device.SourceDeviceId })
            .ToArrayAsync(ct);
        if (points.Length > Metrics.Length)
            return Metrics.Select(metric => Unavailable(metric, "partial", "ambiguousMeasurementIdentity")).ToArray();

        var result = new List<Input>(Metrics.Length);
        foreach (var metric in Metrics)
        {
            var point = points.SingleOrDefault(point => point.Source == "smhi" && point.SourceDeviceId == station &&
                point.Key == metric.Key);
            result.Add(point switch
            {
                null => Unavailable(metric, "missing", "measurementPointMissing"),
                _ when point.Unit != metric.Unit || point.Kind != metric.Kind =>
                    Unavailable(metric, "partial", "measurementIdentityMismatch"),
                _ => await ReadMetricAsync(db, metric, station, point.Id, asOf.ToUniversalTime(), ct)
            });
        }

        return result.ToArray();
    }

    private static async Task<Input> ReadMetricAsync(HomeOpsDbContext db, Metric metric, string station, int pointId,
        DateTimeOffset asOf, CancellationToken ct)
    {
        var samples = db.Measurements.AsNoTracking()
            .Where(sample => sample.MeasurementPointId == pointId && sample.Timestamp <= asOf);
        var timestamp = await samples.MaxAsync(sample => (DateTimeOffset?)sample.Timestamp, ct);
        if (timestamp is not { } latest)
            return Unavailable(metric, "missing", "observationMissing");

        var end = latest.ToUniversalTime();
        var stale = asOf - end > Freshness;
        // The extra two hours cover a Stockholm offset transition and the oldest matching neighbor.
        var historyTicks = TimeSpan.FromHours(Days * 24 + 2).Ticks;
        var since = stale ? end : new DateTimeOffset(Math.Max(0, end.Ticks - historyTicks), TimeSpan.Zero);
        var rows = await samples.Where(sample => sample.Timestamp >= since && sample.Timestamp <= end)
            .OrderByDescending(sample => sample.Timestamp).ThenBy(sample => sample.Id)
            .Take(MaxRows + 1)
            .Select(sample => new { sample.Timestamp, sample.Value })
            .ToArrayAsync(ct);
        if (rows.Length > MaxRows)
            return Unavailable(metric, "partial", "historyRowLimit", end);

        var observations = rows.GroupBy(row => row.Timestamp.ToUniversalTime())
            .Select(group => new Observation(group.Key, group.Select(row => row.Value).Distinct().Order().ToArray()))
            .ToArray();
        var revision = Revision(metric, station, pointId, observations);
        var hourly = observations.ToDictionary(observation => observation.At, observation => observation.Value);
        if (!hourly.TryGetValue(end, out var value))
            return Unavailable(metric, "missing", "observationMissing", revision: revision);
        if (value is not { } observed)
            return Unavailable(metric, "partial", "conflictingObservation", end, revision: revision);
        if (stale)
            return Unavailable(metric, "stale", "staleObservation", end, observed, revision);

        var allHours = Enumerable.Range(0, Days)
            .Select(day => AllHoursBlock(end.AddHours(-24 * day), hourly)).ToArray();
        var blocks = metric.MatchTime
            ? Enumerable.Range(1, Days).Select(day => MatchedBlock(end, day, observations, hourly)).ToArray()
            : allHours;
        if (allHours.Concat(blocks).Any(block => IsBeforeHistory(block, observations[^1].At)))
        {
            var earliest = await samples.MinAsync(sample => (DateTimeOffset?)sample.Timestamp, ct);
            if (earliest is { } first)
            {
                MarkPrehistory(allHours, first);
                if (metric.MatchTime)
                    MarkPrehistory(blocks, first);
            }
        }

        var validBlocks = blocks.Count(block => block.Value.HasValue);
        var knownSlots = blocks.Sum(block => block.Slots);
        var expectedSlots = blocks.Sum(block => block.ExpectedSlots);
        var reasons = blocks.Select(block => block.Exclusion).OfType<string>().Distinct().ToList();
        if (observations.Any(observation => observation.Value is null))
            reasons.Add("conflictingHistory");
        if (validBlocks < 5)
            reasons.Add("fewReferenceBlocks");
        if (knownSlots * 4 < expectedSlots * 3)
            reasons.Add("insufficientHistoryCoverage");

        var supported = validBlocks >= 5 && knownSlots * 4 >= expectedSlots * 3;
        var confidence = supported
            ? validBlocks == Days && knownSlots * 10 >= expectedSlots * 9 &&
                !reasons.Contains("conflictingHistory") ? "moderate" : "limited"
            : "none";
        var trend = ThreeHourChange(end, observed, hourly);
        var shift = supported && validBlocks == Days
            ? new Change("P3D", Stats.Median(blocks.Take(3).Select(block => block.Value!.Value)) -
                Stats.Median(blocks.Skip(3).Select(block => block.Value!.Value)))
            : null;

        return new Input(metric.Name, metric.Unit, "instant", null, end, observed,
            supported ? "available" : "insufficientHistory",
            new Reference(metric.ReferenceType, blocks, Days, confidence, reasons.Distinct().ToArray()), trend, shift,
            end, metric.MatchTime ? allHours : null, revision);
    }

    private static bool IsBeforeHistory(Block block, DateTimeOffset earliest) =>
        block.Exclusion == "incompleteReferenceBlock" && block.End < earliest;

    private static void MarkPrehistory(Block[] blocks, DateTimeOffset earliest)
    {
        for (var index = 0; index < blocks.Length; index++)
        {
            if (IsBeforeHistory(blocks[index], earliest))
                blocks[index] = blocks[index] with { Exclusion = "prehistory" };
        }
    }

    private static Block AllHoursBlock(DateTimeOffset end, IReadOnlyDictionary<DateTimeOffset, double?> samples)
    {
        var start = end.AddHours(-24);
        var positions = Enumerable.Range(0, 24).Select(hour => start.AddHours(hour));
        return HourlyBlock(start, end, positions, samples, 18, 24);
    }

    private static Block MatchedBlock(DateTimeOffset target, int day, Observation[] observations,
        IReadOnlyDictionary<DateTimeOffset, double?> samples)
    {
        if (Stockholm.Match(target, day) is not { } center)
        {
            var nominal = TimeZoneInfo.ConvertTime(target, Stockholm.Zone).AddDays(-day);
            return new Block(nominal.AddHours(-1), nominal.AddHours(1), null, 0, 0, 3,
                "unmatchedLocalTime");
        }

        var start = TimeZoneInfo.ConvertTime(center.AddHours(-1), Stockholm.Zone);
        var end = TimeZoneInfo.ConvertTime(center.AddHours(1), Stockholm.Zone);
        if (end >= target)
            return new Block(start, end, null, 0, 0, 3, "referenceOverlap");

        var window = observations.Where(observation => observation.At >= start && observation.At <= end).ToArray();
        if (window.All(observation => (observation.At - start).Ticks % TimeSpan.TicksPerHour == 0))
            return HourlyBlock(start, end, [start, center, end], samples, 2, 3);

        var slots = window.Where(observation => observation.At < end)
            .GroupBy(observation => (observation.At - start).Ticks / Slot.Ticks)
            .Where(slot => slot.All(observation => observation.Value.HasValue))
            .OrderBy(slot => slot.Key)
            .Select(slot => (At: start.AddTicks(slot.Key * Slot.Ticks),
                Value: Stats.Median(slot.Select(observation => observation.Value!.Value))))
            .ToArray();
        var covered = slots.Length >= 6 && slots[0].At < center && slots[^1].At >= center;
        return MakeBlock(start, end, slots, 8, covered);
    }

    private static Block HourlyBlock(DateTimeOffset start, DateTimeOffset end, IEnumerable<DateTimeOffset> positions,
        IReadOnlyDictionary<DateTimeOffset, double?> samples, int minimum, int expected)
    {
        var valid = positions.Select(at => (At: at, Value: samples.GetValueOrDefault(at)))
            .Where(position => position.Value.HasValue)
            .Select(position => (position.At, position.Value!.Value)).ToArray();
        return MakeBlock(start, end, valid, expected, valid.Length >= minimum);
    }

    private static Block MakeBlock(DateTimeOffset start, DateTimeOffset end, (DateTimeOffset At, double Value)[] valid,
        int expected, bool covered)
    {
        var values = valid.Select(slot => slot.Value).ToArray();
        return new Block(start, end, covered ? Stats.Median(values) : null, covered ? 1 : 0, valid.Length, expected,
            covered ? null : "incompleteReferenceBlock", values, valid.Select(slot => slot.At).ToArray());
    }

    private static Change? ThreeHourChange(DateTimeOffset end, double observed,
        IReadOnlyDictionary<DateTimeOffset, double?> samples)
    {
        if (samples.GetValueOrDefault(end.AddHours(-3)) is not { } previous ||
            samples.GetValueOrDefault(end.AddHours(-2)) is null ||
            samples.GetValueOrDefault(end.AddHours(-1)) is null)
            return null;

        return new Change("PT3H", observed - previous);
    }

    private static string Revision(Metric metric, string station, int pointId, Observation[] observations)
    {
        var input = new StringBuilder().AppendLine(station).AppendLine(metric.Key)
            .AppendLine(metric.Unit).AppendLine(pointId.ToString(CultureInfo.InvariantCulture));
        foreach (var observation in observations)
        {
            input.AppendLine(observation.At.UtcTicks.ToString(CultureInfo.InvariantCulture));
            foreach (var value in observation.Values)
                input.AppendLine(value.ToString("G29", CultureInfo.InvariantCulture));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString())));
    }

    private static Input Unavailable(Metric metric, string status, string reason, DateTimeOffset? end = null,
        double? observed = null, string? revision = null) =>
        new(metric.Name, metric.Unit, "instant", null, end, observed, status,
            new Reference(metric.ReferenceType, [], Days, "none", [reason]), Watermark: end, Revision: revision);

    private sealed record Metric(string Name, string Key, string Kind, string Unit, bool MatchTime)
    {
        public string ReferenceType => MatchTime ? "localTime7d" : "allHours7d";
    }

    private sealed record Observation(DateTimeOffset At, decimal[] Values)
    {
        public double? Value => Values.Length == 1 ? (double)Values[0] : null;
    }
}
