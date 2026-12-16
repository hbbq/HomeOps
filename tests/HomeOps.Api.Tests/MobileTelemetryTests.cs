using System.Net;
using HomeOps.Api.Data;
using HomeOps.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class MobileTelemetryTests
{
    private static readonly DateTimeOffset SampleTime = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
    private static readonly MobileTelemetryReport Report = new(new string('a', 64), "2026-12-16T09:00:00Z",
        "OnePlus 13", 64, true, "usb", 27.1, "wifi", "private-ssid", 32L * 1024 * 1024 * 1024,
        false, "16", "1.0");

    [Fact]
    public void RequiresDirectLoopbackWithoutProxyOrBrowserOrigin()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Host = new HostString("127.0.0.1", 54110);
        Assert.True(MobileTelemetryEndpoints.IsAllowed(context));
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.False(MobileTelemetryEndpoints.IsAllowed(context));
        context.Request.Headers.Clear();
        context.Request.Headers["Origin"] = "https://example.test";
        Assert.False(MobileTelemetryEndpoints.IsAllowed(context));
        context.Request.Headers.Clear();
        context.Request.Host = new HostString("example.test", 54110);
        Assert.False(MobileTelemetryEndpoints.IsAllowed(context));
        context.Request.Host = new HostString("127.0.0.1", 54110);
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.25");
        Assert.False(MobileTelemetryEndpoints.IsAllowed(context));
    }

    [Fact]
    public void ValidatesRequiredFieldsTimestampAndNumericRanges()
    {
        Assert.True(MobileTelemetryEndpoints.TryValidate(Report, SampleTime, out var observed));
        Assert.Equal(SampleTime, observed);
        Assert.True(MobileTelemetryEndpoints.TryValidate(
            Report with { ObservedAt = "2026-12-16T09:00:00.123+00:00", BatteryPercent = null },
            SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { DeviceId = new string('A', 64) }, SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { Model = " " }, SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { ObservedAt = "2026-12-16T09:00:00" }, SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { BatteryPercent = 101 }, SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { BatteryTemperatureC = double.NaN }, SampleTime, out _));
        Assert.False(MobileTelemetryEndpoints.TryValidate(Report with { AvailableStorageBytes = -1 }, SampleTime, out _));
    }

    [Fact]
    public async Task PersistsDeviceAndMeasurementHistoryWithoutLettingStaleUploadsReplaceTheSnapshot()
    {
        var factory = new Factory();
        var store = new MobileTelemetryStore(factory);
        var newerAt = SampleTime.AddMinutes(1);
        var uploadedAt = newerAt.AddSeconds(3);
        var token = CancellationToken.None;
        await store.RecordAsync(Report, SampleTime, SampleTime.AddSeconds(1), token);
        await store.RecordAsync(Report with
        {
            ObservedAt = "2026-12-16T09:01:00Z", BatteryPercent = 63, WifiName = null, Charging = null
        }, newerAt, newerAt.AddSeconds(1), token);
        await store.RecordAsync(Report with { Model = "Old name", BatteryPercent = 90 }, SampleTime, uploadedAt, token);

        var snapshot = Assert.Single(await store.ReadAsync(token));
        Assert.Equal(newerAt, snapshot.ObservedAt);
        Assert.Equal(uploadedAt, snapshot.LastSuccessfulUploadAt);
        Assert.Equal(63, snapshot.Report.BatteryPercent);
        Assert.Null(snapshot.Report.Charging);
        Assert.Null(snapshot.Report.WifiName);
        Assert.NotEqual(Report.DeviceId, snapshot.Report.DeviceId);

        await using var db = factory.CreateDbContext();
        var device = Assert.Single(await db.Devices.ToListAsync(token));
        Assert.Equal("OnePlus 13", device.Name);
        Assert.Equal(snapshot.Report.DeviceId, device.SourceDeviceId);
        var battery = await db.MeasurementPoints.Include(point => point.Measurements)
            .SingleAsync(point => point.Key == "batteryPercent", token);
        Assert.Equal(new[] { 64m, 63m }, battery.Measurements.OrderBy(row => row.Timestamp).Select(row => row.Value));
        var latest = Assert.IsType<Ok<List<LatestMeasurementResponse>>>(
            await HomeOpsEndpoints.GetLatestMeasurementsAsync(factory, token));
        Assert.Equal(63m, Assert.Single(latest.Value!, reading => reading.PointKey == "batteryPercent").Value);
    }

    private sealed class Factory : IDbContextFactory<HomeOpsDbContext>
    {
        private readonly DbContextOptions<HomeOpsDbContext> options = new DbContextOptionsBuilder<HomeOpsDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        public HomeOpsDbContext CreateDbContext() => new(options);
    }
}
