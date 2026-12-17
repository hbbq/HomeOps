using System.Text.Json;
using HomeOps.Api.Data;
using HomeOps.Api.History;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class EnvironmentHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 23, 0, 0, TimeSpan.Zero);
    private const string TemperatureKey = "main/temperatureMeasurement/temperature";
    private const string EnergyKey = "main/energyMeter/energy";

    [Fact]
    public async Task HistoryUsesHalfOpenUtcWindowAndExcludesSensitiveOrUnobservedSeries()
    {
        await using var db = CreateContext();
        var end = Start.AddDays(2);
        AddPoint(db, "smartthings", TemperatureKey, "temperature", "F",
            (Start.AddTicks(-1), 200), (Start, 68), (Start.AddHours(1), 77), (end, 200));
        AddPoint(db, "smhi", "temperature", "temperature", "°C", (Start, -2));
        AddPoint(db, "simulator", TemperatureKey, "temperature", "C", (Start, 100));
        AddPoint(db, "forecast", "temperature", "temperature", "°C", (Start, 100));
        AddPoint(db, "smartthings", "main/contactSensor/contact", "boolean", null, (Start, 1));
        AddPoint(db, "smartthings", TemperatureKey, "temperature", "%", (Start, 100));
        var disabled = AddPoint(db, "smartthings", TemperatureKey, "temperature", "C", (Start, 100));
        disabled.IsEnabled = false;
        await db.SaveChangesAsync();

        var history = await EnvironmentHistory.ReadAsync(db, Start.ToOffset(TimeSpan.FromHours(1)), end, default);
        Assert.Equal(TimeSpan.Zero, history.Start.Offset);
        Assert.False(history.Truncated);
        var indoor = FindMetric(history, "indoor-temperature");
        Assert.Equal("observed", indoor.Status);
        Assert.Equal("°C", indoor.Unit);
        Assert.Equal(2L, indoor.Summary.SampleCount);
        Assert.Equal(22.5m, indoor.Summary.Average);
        Assert.Equal(Start, indoor.Summary.FirstObservedAt);
        Assert.Equal(Start.AddHours(1), indoor.Summary.LastObservedAt);
        Assert.Collection(indoor.Days,
            day => Assert.Equal(20m, day.Summary.Minimum),
            day => Assert.Equal(25m, day.Summary.Maximum),
            day => Assert.Null(day.Summary.Average));

        Assert.Equal(-2m, FindMetric(history, "outdoor-temperature").Summary.Average);
        Assert.Equal("no-observations", FindMetric(history, "power").Status);
        Assert.Equal("not-collected", FindMetric(history, "weather-condition").Status);
        Assert.Empty(FindMetric(history, "weather-condition").Days);
        var json = JsonSerializer.Serialize(history, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("private-", json, StringComparison.Ordinal);
        Assert.DoesNotContain("pointId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("contact", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnergyTracksIncreasesWithinAMeterWithoutBridgingResetsOrConflicts()
    {
        await using var db = CreateContext();
        AddPoint(db, "smartthings", EnergyKey, "energy", "kWh",
            (Start.AddMinutes(-1), 99), (Start, 100), (Start.AddHours(1), 102), (Start.AddHours(2), 1),
            (Start.AddHours(3), 4), (Start.AddHours(4), 5), (Start.AddHours(4), 6),
            (Start.AddHours(5), 10), (Start.AddHours(6), 12));
        AddPoint(db, "smartthings", EnergyKey, "energy", "Wh",
            (Start.AddHours(2), 1000), (Start.AddHours(3), 2000));
        await db.SaveChangesAsync();

        var history = await EnvironmentHistory.ReadAsync(db, Start, Start.AddDays(1), default);
        var energy = FindMetric(history, "energy");
        Assert.Equal(8m, energy.Summary.ObservedCounterIncrease);
        Assert.Equal(4L, energy.Summary.CounterIntervals);
        Assert.Null(energy.Days[0].Summary.ObservedCounterIncrease);
        Assert.Equal(6m, energy.Days[1].Summary.ObservedCounterIncrease);
        Assert.Equal(3L, energy.Days[1].Summary.CounterIntervals);
    }

    [Fact]
    public async Task ObservedPrecipitationPreservesDrySamplesAndOmitsAMixedStationTotal()
    {
        await using var db = CreateContext();
        AddPoint(db, "smhi", "precipitation", "precipitation", "mm",
            (Start, 0), (Start.AddHours(1), 2));
        AddPoint(db, "smhi", "precipitation", "precipitation", "mm", (Start.AddHours(2), 4));
        AddPoint(db, "forecast", "precipitation", "precipitation", "mm", (Start, 100));
        await db.SaveChangesAsync();

        var history = await EnvironmentHistory.ReadAsync(db, Start, Start.AddDays(1), default);
        var precipitation = FindMetric(history, "precipitation");
        Assert.Equal(3L, precipitation.Summary.SampleCount);
        Assert.Null(precipitation.Summary.ObservedPrecipitationTotal);
        Assert.Equal(0m, precipitation.Days[0].Summary.ObservedPrecipitationTotal);
        Assert.Null(precipitation.Days[1].Summary.ObservedPrecipitationTotal);
    }

    [Fact]
    public async Task HistoryRejectsNonPositiveAndOversizedWindows()
    {
        await using var db = CreateContext();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => EnvironmentHistory.ReadAsync(db, Start, Start, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => EnvironmentHistory.ReadAsync(db, Start, Start.AddDays(31).AddTicks(1), default));
    }

    private static EnvironmentHistoryMetric FindMetric(EnvironmentHistoryResult result, string metric) =>
        Assert.Single(result.Metrics, item => item.Metric == metric);

    private static HomeOpsDbContext CreateContext() => new(new DbContextOptionsBuilder<HomeOpsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Device AddPoint(HomeOpsDbContext db, string source, string key, string kind, string? unit,
        params (DateTimeOffset Timestamp, decimal Value)[] samples)
    {
        var device = new Device
        {
            Source = source,
            SourceDeviceId = $"private-{Guid.NewGuid()}",
            Name = "private-device",
            MeasurementPoints =
            [
                new MeasurementPoint
                {
                    Name = "private-measurement",
                    Key = key,
                    Kind = kind,
                    Unit = unit,
                    Measurements = samples.Select(sample => new Measurement
                        { Timestamp = sample.Timestamp, Value = sample.Value }).ToList()
                }
            ]
        };
        db.Devices.Add(device);
        return device;
    }
}
