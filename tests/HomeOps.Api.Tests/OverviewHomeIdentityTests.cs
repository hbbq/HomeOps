using System.Text.Json;
using HomeOps.Api.Acquisition;
using HomeOps.Api.Data;
using HomeOps.Api.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OverviewHomeIdentityTests
{
    [Fact]
    public async Task OverviewRetainsDeviceAssociationWithoutExposingItInLegacySnapshot()
    {
        var factory = new Factory();
        var now = TimeProvider.System.GetUtcNow();
        var first = Sensor("provider-first", "temperature", 21m, now);
        var second = Sensor("provider-second", "temperature", 19m, now);
        second.MeasurementPoints.Add(Point("battery", 10m, now));
        await using (var db = factory.CreateDbContext())
        {
            db.Devices.AddRange(first, second);
            await db.SaveChangesAsync();
        }

        var source = new HomeOperationsSource(factory, Options.Create(new OperationsOptions()),
            TimeProvider.System, new AcquisitionHealthMonitor(), Options.Create(new SmartThingsOptions()));
        using var collector = new OperationsCollector([source], TimeProvider.System, NullLogger<OperationsCollector>.Instance);
        await collector.RefreshAsync(source, CancellationToken.None);
        var overview = Assert.IsType<HomeOperationsData>(collector.OverviewSnapshot().Sources["home"].Data);
        var legacy = Assert.IsType<HomeOperationsData>(collector.Snapshot().Sources["home"].Data);

        var battery = Assert.Single(overview.Measurements, point => point.Kind == "battery");
        var matchingTemperature = Assert.Single(overview.Measurements,
            point => point.Kind == "temperature" && point.DeviceId == battery.DeviceId);
        Assert.Equal(second.Id, battery.DeviceId);
        Assert.Equal(19m, matchingTemperature.Value);
        Assert.All(overview.Measurements, point => Assert.Equal("Same sensor display name", point.DeviceName));

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.DoesNotContain("deviceId", JsonSerializer.Serialize(legacy, jsonOptions), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider-second", JsonSerializer.Serialize(overview, jsonOptions), StringComparison.Ordinal);
    }

    private static Device Sensor(string sourceId, string kind, decimal value, DateTimeOffset timestamp) =>
        new()
        {
            Source = "smartthings", SourceDeviceId = sourceId, Name = "Same sensor display name",
            MeasurementPoints = [Point(kind, value, timestamp)]
        };

    private static MeasurementPoint Point(string kind, decimal value, DateTimeOffset timestamp) =>
        new()
        {
            Key = kind, Name = kind, Kind = kind,
            ExposedMeasurements = [new ExposedMeasurement { Value = value, Timestamp = timestamp }]
        };

    private sealed class Factory : IDbContextFactory<HomeOpsDbContext>
    {
        private readonly DbContextOptions<HomeOpsDbContext> _options = new DbContextOptionsBuilder<HomeOpsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public HomeOpsDbContext CreateDbContext() => new(_options);
    }
}
