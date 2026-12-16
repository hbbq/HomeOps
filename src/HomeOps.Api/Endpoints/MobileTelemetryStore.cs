using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.Endpoints;

internal sealed class MobileTelemetryStore(IDbContextFactory<HomeOpsDbContext> factory)
{
    internal const string Source = "bqmobile";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict
    };

    private readonly SemaphoreSlim gate = new(1, 1);

    internal async Task RecordAsync(MobileTelemetryReport report, DateTimeOffset observedAt,
        DateTimeOffset receivedAt, CancellationToken cancellationToken)
    {
        var sourceDeviceId = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.ASCII.GetBytes(report.DeviceId!)));

        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var device = await db.Devices.Include(device => device.MeasurementPoints)
                .SingleOrDefaultAsync(device => device.Source == Source && device.SourceDeviceId == sourceDeviceId,
                    cancellationToken);
            if (device is null)
            {
                device = new Device { Source = Source, SourceDeviceId = sourceDeviceId, Name = report.Model! };
                db.Devices.Add(device);
            }

            var previous = device.MobileTelemetryJson is { } json
                ? JsonSerializer.Deserialize<MobileTelemetrySnapshot>(json, Json)
                : null;
            if (previous is null || observedAt > previous.ObservedAt)
            {
                device.Name = report.Model!;
                StoreMeasurements(device, report, observedAt);
                var lastUpload = previous is not null && previous.LastSuccessfulUploadAt > receivedAt
                    ? previous.LastSuccessfulUploadAt : receivedAt;
                device.MobileTelemetryJson = JsonSerializer.Serialize(new MobileTelemetrySnapshot(
                    observedAt, lastUpload, report with { DeviceId = sourceDeviceId }), Json);
            }
            else if (receivedAt > previous.LastSuccessfulUploadAt)
            {
                device.MobileTelemetryJson = JsonSerializer.Serialize(
                    previous with { LastSuccessfulUploadAt = receivedAt }, Json);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<IReadOnlyList<MobileTelemetrySnapshot>> ReadAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var reports = await db.Devices.AsNoTracking()
            .Where(device => device.Source == Source && device.MobileTelemetryJson != null)
            .OrderBy(device => device.Id)
            .Select(device => device.MobileTelemetryJson!)
            .ToListAsync(cancellationToken);
        return reports.Select(json => JsonSerializer.Deserialize<MobileTelemetrySnapshot>(json, Json)!).ToArray();
    }

    private static void StoreMeasurements(Device device, MobileTelemetryReport report, DateTimeOffset timestamp)
    {
        var samples = new (string Key, string Name, string Kind, string? Unit, decimal? Value)[]
        {
            ("batteryPercent", "Battery", "battery", "%", report.BatteryPercent),
            ("charging", "Charging", "boolean", null, BooleanValue(report.Charging)),
            ("batteryTemperatureC", "Battery temperature", "temperature", "C", (decimal?)report.BatteryTemperatureC),
            ("availableStorage", "Available storage", "storage", "GiB", report.AvailableStorageBytes / 1073741824m),
            ("batterySaver", "Battery Saver", "boolean", null, BooleanValue(report.BatterySaver))
        };
        foreach (var (key, name, kind, unit, value) in samples)
        {
            if (value is not { } reading)
                continue;
            var point = device.MeasurementPoints.SingleOrDefault(point => point.Key == key);
            if (point is null)
            {
                point = new MeasurementPoint { Key = key, Name = name, Kind = kind, Unit = unit };
                device.MeasurementPoints.Add(point);
            }

            point.Measurements.Add(new Measurement { Value = reading, Timestamp = timestamp });
            point.ExposedMeasurements.Add(new ExposedMeasurement { Value = reading, Timestamp = timestamp });
        }
    }

    private static decimal? BooleanValue(bool? value) => value.HasValue ? (value.Value ? 1m : 0m) : null;
}

internal sealed record MobileTelemetrySnapshot(
    DateTimeOffset ObservedAt, DateTimeOffset LastSuccessfulUploadAt, MobileTelemetryReport Report);
