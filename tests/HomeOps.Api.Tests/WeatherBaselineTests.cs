using HomeOps.Api.Acquisition;
using HomeOps.Api.Data;
using HomeOps.Api.History.Baselines;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class WeatherBaselineTests
{
    private static readonly DateTimeOffset Target = new(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
    private static readonly SmhiWeatherOptions Options = new() { Enabled = true, StationId = "72420" };

    [Fact]
    public async Task SameTimeReferenceUsesSevenDailyVotesAndExcludesOtherSourcesAndFutureRows()
    {
        await using var db = CreateContext();
        var point = AddTemperature(db, Options.StationId,
            Enumerable.Range(1, 7).SelectMany(day => Enumerable.Range(-1, 3)
                .Select(hour => (Target.AddDays(-day).AddHours(hour), (decimal)day)))
            .Concat([(Target, 12m), (Target, 12m), (Target.AddHours(1), 99m),
                (Target.AddHours(-1), 11m), (Target.AddHours(-2), 10m), (Target.AddHours(-3), 9m)]));
        AddTemperature(db, "other-station", [(Target, 42m)]);
        AddTemperature(db, Options.StationId, [(Target, 43m)], "forecast");
        await db.SaveChangesAsync();

        var input = await TemperatureAsync(db, Target.AddMinutes(50));

        Assert.Equal("available", input.Status);
        Assert.Equal(Target, input.End);
        Assert.Equal(Target, input.Watermark);
        Assert.Equal(12d, input.Observed);
        Assert.Equal("localTime7d", input.Reference.Type);
        Assert.Equal(Enumerable.Range(1, 7).Select(day => (double?)day),
            input.Reference.Blocks.Select(block => block.Value));
        Assert.Equal(3d, input.Trend?.Delta);
        Assert.Equal(-3.5d, input.Shift?.Delta);
        Assert.All(input.Reference.Blocks, block =>
            Assert.All(block.Times!, timestamp => Assert.True(timestamp < Target)));
        Assert.All(input.Alternatives!, block =>
            Assert.All(block.Times!, timestamp => Assert.True(timestamp < Target)));

        point.Measurements.Single(row => row.Timestamp == Target.AddDays(-3)).Value = 15m;
        await db.SaveChangesAsync();
        var corrected = await TemperatureAsync(db, Target.AddMinutes(50));
        Assert.NotEqual(input.Revision, corrected.Revision);
    }

    [Fact]
    public async Task ConflictingTargetWithholdsObservationEvenWithAnEarlierValidPoint()
    {
        await using var db = CreateContext();
        AddTemperature(db, Options.StationId, [(Target, 12m), (Target, 13m), (Target.AddHours(-1), 11m)]);
        await db.SaveChangesAsync();

        var input = await TemperatureAsync(db, Target);

        Assert.Equal(Target, input.End);
        Assert.Equal("partial", input.Status);
        Assert.Null(input.Observed);
        Assert.Contains("conflictingObservation", input.Reference.Reasons);
    }

    [Fact]
    public async Task StaleObservationIsRetainedAndMissingMetricIsReported()
    {
        await using var db = CreateContext();
        var old = Target.AddDays(-30);
        AddTemperature(db, Options.StationId, [(old, 12m), (Target.AddHours(1), 99m)]);
        await db.SaveChangesAsync();

        var results = await WeatherBaselines.ReadAsync(db, Options, Target, default);
        var temperature = FindTemperature(results);
        var wind = Assert.Single(results, item => item.Metric == "wind.speed");

        Assert.Equal("stale", temperature.Status);
        Assert.Equal(old, temperature.End);
        Assert.Equal(12d, temperature.Observed);
        Assert.Empty(temperature.Reference.Blocks);
        Assert.Equal("missing", wind.Status);
        Assert.Null(wind.End);
    }

    [Fact]
    public async Task IrregularSamplingUsesSlotMediansAndRequiresSixOccupiedSlots()
    {
        await using var db = CreateContext();
        var day1 = Target.AddDays(-1).AddHours(-1);
        var day2 = Target.AddDays(-2).AddHours(-1);
        var point = AddTemperature(db, Options.StationId,
            Enumerable.Range(0, 6).Select(slot => (day1.AddMinutes(15 * slot + 1), (decimal)slot))
                .Concat(Enumerable.Range(0, 5).Select(slot => (day2.AddMinutes(15 * slot + 1), (decimal)slot)))
                .Concat([(day1.AddMinutes(2), 99m), (day1.AddMinutes(3), 99m),
                    (day2.AddMinutes(2), 99m), (Target, 12m)]));
        await db.SaveChangesAsync();

        var input = await TemperatureAsync(db, Target);

        Assert.Equal("insufficientHistory", input.Status);
        Assert.Equal(3.5, input.Reference.Blocks[0].Value);
        Assert.Equal(6, input.Reference.Blocks[0].Slots);
        Assert.Equal(8, input.Reference.Blocks[0].ExpectedSlots);
        Assert.Null(input.Reference.Blocks[1].Value);
        Assert.Equal(5, input.Reference.Blocks[1].Slots);
        Assert.Equal("prehistory", input.Reference.Blocks[2].Exclusion);

        point.Measurements.Add(new Measurement { Timestamp = Target.AddDays(-30), Value = 10m });
        await db.SaveChangesAsync();

        var withEarlierHistory = await TemperatureAsync(db, Target);
        Assert.Equal("incompleteReferenceBlock", withEarlierHistory.Reference.Blocks[2].Exclusion);
    }

    [Fact]
    public async Task SevenValidDailyBlocksStillRequireAtLeastSeventyFivePercentSlotCoverage()
    {
        await using var db = CreateContext();
        AddTemperature(db, Options.StationId,
            Enumerable.Range(1, 7).SelectMany(day => new[]
                { (Target.AddDays(-day).AddHours(-1), 10m), (Target.AddDays(-day).AddHours(1), 12m) })
            .Append((Target, 12m)));
        await db.SaveChangesAsync();

        var input = await TemperatureAsync(db, Target);

        Assert.All(input.Reference.Blocks, block => Assert.Equal(11d, block.Value));
        Assert.Equal("insufficientHistory", input.Status);
        Assert.Contains("insufficientHistoryCoverage", input.Reference.Reasons);
        Assert.Null(input.Shift);
    }

    [Fact]
    public async Task MissingStockholmClockPositionDoesNotBorrowAReferenceFromAnotherLocalHour()
    {
        await using var db = CreateContext();
        var afterSpringTransition = new DateTimeOffset(2026, 3, 30, 0, 0, 0, TimeSpan.Zero);
        var previousDay = afterSpringTransition.AddDays(-1);
        AddTemperature(db, Options.StationId,
            [(afterSpringTransition, 12m), (previousDay, 3m), (previousDay.AddHours(-1), 2m),
                (previousDay.AddHours(1), 4m)]);
        await db.SaveChangesAsync();

        var input = await TemperatureAsync(db, afterSpringTransition);

        Assert.Equal("unmatchedLocalTime", input.Reference.Blocks[0].Exclusion);
        Assert.Null(input.Reference.Blocks[0].Value);
    }

    [Fact]
    public async Task AllHoursUsesCompleteElapsedBlocksAndTrendBreaksOnMissingOrConflictingHours()
    {
        await using var db = CreateContext();
        AddPoint(db, Options.StationId, "smhi", "wind-speed", "wind-speed", "m/s",
            Enumerable.Range(1, 168).Where(hour => hour != 2 && hour is not (>= 49 and <= 55))
                .Select(hour => (Target.AddHours(-hour), (decimal)(hour % 4)))
                .Concat([(Target, 10m), (Target.AddHours(-1), 8m)]));
        await db.SaveChangesAsync();

        var results = await WeatherBaselines.ReadAsync(db, Options, Target, default);
        var wind = Assert.Single(results, item => item.Metric == "wind.speed");

        Assert.Equal("available", wind.Status);
        Assert.Equal("allHours7d", wind.Reference.Type);
        Assert.Equal(6, wind.Reference.Blocks.Count(block => block.Value.HasValue));
        Assert.Equal(22, wind.Reference.Blocks[0].Slots);
        Assert.Equal(17, wind.Reference.Blocks[2].Slots);
        Assert.Contains(0d, wind.Reference.Blocks[0].Values!);
        Assert.Contains("conflictingHistory", wind.Reference.Reasons);
        Assert.Null(wind.Trend);
        Assert.Null(wind.Shift);
    }

    private static HomeOpsDbContext CreateContext() => new(new DbContextOptionsBuilder<HomeOpsDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<Input> TemperatureAsync(HomeOpsDbContext db, DateTimeOffset asOf) =>
        FindTemperature(await WeatherBaselines.ReadAsync(db, Options, asOf, default));

    private static Input FindTemperature(Input[] inputs) =>
        Assert.Single(inputs, input => input.Metric == "outdoor.temperature");

    private static MeasurementPoint AddTemperature(HomeOpsDbContext db, string station,
        IEnumerable<(DateTimeOffset At, decimal Value)> samples, string source = "smhi") =>
        AddPoint(db, station, source, "temperature", "temperature", "\u00B0C", samples);

    private static MeasurementPoint AddPoint(HomeOpsDbContext db, string station, string source, string key,
        string kind, string unit, IEnumerable<(DateTimeOffset At, decimal Value)> samples)
    {
        var point = new MeasurementPoint
        {
            Key = key,
            Kind = kind,
            Name = key,
            Unit = unit,
            Measurements = samples.Select(sample => new Measurement { Timestamp = sample.At, Value = sample.Value }).ToList()
        };
        db.Devices.Add(new Device { Source = source, SourceDeviceId = station, Name = station, MeasurementPoints = [point] });
        return point;
    }
}
