using HomeOps.Api.Data;
using HomeOps.Api.SmartThingsAuth;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.Acquisition;

internal sealed class SmartThingsStreamService(
    SmartThingsLocalStream stream,
    SmartThingsLocalWriter writer,
    SmartThingsStreamHealth health,
    SmartThingsMotionMonitor motion,
    IDbContextFactory<HomeOpsDbContext> factory,
    TimeProvider clock,
    ILogger<SmartThingsStreamService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        SuperviseAsync(RunOnceAsync, health, motion, clock, logger, stoppingToken);

    private async Task RunOnceAsync(CancellationToken token)
    {
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            health.SetPoints(await LoadPointsAsync(db, clock.GetUtcNow(), token));
        }

        await stream.RunAsync(async item =>
        {
            if (item.Kind == "connected")
            {
                writer.ResetSession();
                logger.LogInformation("SmartThings local stream connected");
            }
            if (item.Kind != "measurement")
            {
                health.Apply(item);
                return;
            }

            // Await each commit before reading the next event. A database outage must
            // not tear down the hub session or report the measurement as confirmed.
            string result;
            try
            {
                result = await writer.WriteAsync(item, token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                writer.ResetSession();
                health.Apply(new("storage", clock.GetUtcNow()));
                logger.LogWarning("SmartThings measurement write failed ({Type})", ex.GetType().Name);
                return;
            }
            health.Apply(item with { Kind = result, Value = item.Value is decimal value
                ? decimal.Round(value, 4, MidpointRounding.AwayFromZero) : null });
            if (result == "stored") motion.ObserveStream(item);
        }, token);
    }

    internal static async Task<StreamPoint[]> LoadPointsAsync(HomeOpsDbContext db, DateTimeOffset now,
        CancellationToken token)
    {
        var newDevices = await db.Devices.Where(d => d.IsEnabled && d.Source == "smartthings" &&
            d.LocalMonitoringSince == null).ToListAsync(token);
        foreach (var device in newDevices) device.LocalMonitoringSince = now;
        if (newDevices.Count > 0) await db.SaveChangesAsync(token);

        return await db.MeasurementPoints.AsNoTracking()
            .Where(p => p.Device.IsEnabled && p.Device.Source == "smartthings")
            .Select(p => new StreamPoint(p.DeviceId, p.Id, p.Device.SourceDeviceId, p.Key,
                p.Device.Name, p.Device.LocalMonitoringSince, p.LocalReceivedAt,
                p.Measurements.OrderByDescending(m => m.Timestamp).ThenByDescending(m => m.Id)
                    .Select(m => new StreamChange(m.Value, m.Timestamp)).FirstOrDefault()))
            .ToArrayAsync(token);
    }

    internal static async Task SuperviseAsync(Func<CancellationToken, Task> runOnce,
        SmartThingsStreamHealth health, SmartThingsMotionMonitor motion, TimeProvider clock,
        ILogger logger, CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var start = clock.GetUtcNow();
            health.Apply(new("attempt", start));
            var fault = "stream-ended";
            try
            {
                await runOnce(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                fault = ex switch
                {
                    SmartThingsAuthorizationRequiredException or SmartThingsLocalAuthorizationException => "authorization",
                    SmartThingsLocalConfigurationException => "configuration",
                    InvalidDataException => "invalid-response",
                    TimeoutException or OperationCanceledException => "timeout",
                    Microsoft.Data.SqlClient.SqlException => "storage",
                    _ => "connection"
                };
                logger.LogWarning("SmartThings stream unavailable ({Fault}, {Type})", fault, ex.GetType().Name);
            }
            if (token.IsCancellationRequested) break;
            var now = clock.GetUtcNow();
            if (now - start >= TimeSpan.FromMinutes(1)) failures = 0;
            health.Disconnect(fault, now);
            motion.ReportUnavailable(fault);
            var delay = RetryDelay(failures, Random.Shared.NextDouble());
            failures = Math.Min(7, failures + 1);
            await Task.Delay(delay, clock, token);
        }
    }

    internal static TimeSpan RetryDelay(int failures, double jitter) =>
        TimeSpan.FromSeconds(Math.Min(120, 2 << Math.Clamp(failures, 0, 7)) * (0.5 + jitter / 2));
}
