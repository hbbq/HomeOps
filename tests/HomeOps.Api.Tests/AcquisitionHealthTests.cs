using System.Text.Json;
using HomeOps.Api.Acquisition;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AcquisitionHealthTests
{
    private static readonly DateTimeOffset Initial = new(2026, 11, 26, 17, 0, 0, TimeSpan.Zero);
    private const string Device = "device";
    private const string TemperatureKey = "main/temperatureMeasurement/temperature";
    private const string PowerKey = "main/powerMeter/power";

    [Fact]
    public void FreshReadConfirmsUnchangedTemperatureWithoutInventingAnObservationTimestamp()
    {
        var health = new AcquisitionHealthMonitor();
        var persistedAt = Initial.AddDays(-8);
        var sample = Sample(TemperatureKey, "temperature", 21.25m, Initial);
        health.Record("smartthings", Initial, Initial, Result([sample]), persisted: true);

        var point = new StoredOperationsPoint(1, Device, TemperatureKey, "Kitchen", "Temperature",
            "temperature", "C", 21m, persistedAt, 2, 1);
        var display = OperationsMeasurements.ToDisplay(point, Initial.AddHours(-6), persistedAt,
            health: health.Get("smartthings"), temperatureDeadband: 0.5m);

        Assert.False(display.Stale);
        Assert.Equal(21m, display.Value);
        Assert.Equal(persistedAt, display.ObservedAt);
        Assert.Equal(persistedAt, display.LastChangedAt);
        Assert.Equal(Initial, display.LastConfirmedAt);
        Assert.Null(display.LastSourceReportedAt);
        Assert.Equal("confirmed", display.ObservationStatus);
        Assert.Null(health.Get("smartthings")!.LastObservationAt);
    }

    [Theory]
    [InlineData("not-reported")]
    [InlineData("device-not-listed")]
    [InlineData("read-failed")]
    [InlineData("provider-data-old")]
    [InlineData("unknown")]
    public void CurrentCollectionDistinguishesOldPowerFromMissingCoverage(string expected)
    {
        var health = new AcquisitionHealthMonitor();
        var old = Initial.AddDays(-100);
        var point = new StoredOperationsPoint(2, Device, PowerKey, "Plug", "Power", "power", "W", 0m, old, 1, null);
        var read = expected switch
        {
            "device-not-listed" => new AcquisitionReadResult([], Initial,
                ListedDevices: new HashSet<string>(["another-device"]), ReadDevices: new HashSet<string>(["another-device"])),
            "read-failed" => new AcquisitionReadResult([], Initial, ListedDevices: new HashSet<string>([Device]),
                ReadDevices: new HashSet<string>(), FailedCount: 1, Fault: "upstream-unavailable"),
            "provider-data-old" => Result([Sample(PowerKey, "power", 0m, Initial, old)]),
            "unknown" => Result([Sample(PowerKey, "power", 0m, Initial)]),
            _ => Result([])
        };
        health.Record("smartthings", Initial, Initial, read, persisted: true);

        var display = OperationsMeasurements.ToDisplay(point, Initial.AddHours(-6), null,
            health: health.Get("smartthings"), temperatureDeadband: 0.5m);
        Assert.True(display.Stale);
        Assert.Equal(expected, display.ObservationStatus);
        Assert.Equal(expected is "provider-data-old" or "unknown" ? Initial : (DateTimeOffset?)null,
            display.LastConfirmedAt);
        Assert.Equal(expected == "provider-data-old" ? old : (DateTimeOffset?)null, display.LastSourceReportedAt);
    }

    [Fact]
    public void ProviderContactCollectionAndObservationHaveIndependentClocks()
    {
        var health = new AcquisitionHealthMonitor();
        var observed = Initial.AddHours(-1);
        var sample = Sample(TemperatureKey, "temperature", 21m, Initial, observed);
        health.Record("smartthings", Initial, Initial.AddSeconds(2), Result([sample]), persisted: true);

        var failed = Initial.AddMinutes(1);
        health.Record("smartthings", failed, failed, new AcquisitionReadResult([], FailedCount: 1,
            Fault: "authorization"), persisted: true);
        var unavailable = health.Get("smartthings")!;
        Assert.Equal("offline", unavailable.Status);
        Assert.Equal(Initial, unavailable.LastContactAt);
        Assert.Equal(Initial.AddSeconds(2), unavailable.LastSuccessfulCycleAt);
        Assert.Equal(observed, unavailable.LastObservationAt);
        Assert.Equal("authorization", unavailable.Fault);

        var recoveredContact = Initial.AddMinutes(2);
        health.Record("smartthings", recoveredContact, recoveredContact.AddSeconds(4),
            Result([sample with { ConfirmedAt = recoveredContact }], recoveredContact), persisted: false);
        var degraded = health.Get("smartthings")!;
        Assert.Equal("partial", degraded.Status);
        Assert.Equal("storage", degraded.Fault);
        Assert.Equal(recoveredContact, degraded.LastContactAt);
        Assert.Equal(Initial.AddSeconds(2), degraded.LastSuccessfulCycleAt);
        Assert.Equal(observed, degraded.LastObservationAt);

        health.Record("smartthings", recoveredContact, recoveredContact.AddSeconds(6),
            Result([sample with { ConfirmedAt = recoveredContact }], recoveredContact), persisted: true);
        var recovered = health.Get("smartthings")!;
        Assert.Equal("online", recovered.Status);
        Assert.Null(recovered.Fault);
        Assert.Equal(recoveredContact.AddSeconds(6), recovered.LastSuccessfulCycleAt);
    }

    [Fact]
    public void SmartThingsMapperKeepsFallbackHistoryTimeSeparateFromProviderTime()
    {
        using var json = JsonDocument.Parse("""
            {"components":{"main":{
                "temperatureMeasurement":{"temperature":{"value":20,"unit":"C"}},
                "powerMeter":{"power":{"value":0,"unit":"W","timestamp":"2026-11-20T17:00:00Z"}}
            }}}
            """);

        var samples = SmartThingsMeasurementSource.MapStatus(Device, "Device", json.RootElement, Initial);
        var temperature = Assert.Single(samples, sample => sample.Kind == "temperature");
        var power = Assert.Single(samples, sample => sample.Kind == "power");
        Assert.Equal(Initial, temperature.Timestamp);
        Assert.Equal(Initial, temperature.ConfirmedAt);
        Assert.Null(temperature.ProviderReportedAt);
        Assert.Equal(Initial.AddDays(-6), power.Timestamp);
        Assert.Equal(power.Timestamp, power.ProviderReportedAt);
        Assert.Equal(Initial, power.ConfirmedAt);
    }

    private static MeasurementSample Sample(
        string key, string kind, decimal value, DateTimeOffset confirmedAt, DateTimeOffset? provider = null) =>
        new("smartthings", Device, "Device", key, kind, kind, null, value, provider ?? confirmedAt)
        { ConfirmedAt = confirmedAt, ProviderReportedAt = provider };

    private static AcquisitionReadResult Result(IReadOnlyCollection<MeasurementSample> samples, DateTimeOffset? time = null) =>
        new(samples, time ?? Initial, new HashSet<string>([Device]), new HashSet<string>([Device]));
}
