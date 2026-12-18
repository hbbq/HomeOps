using HomeOps.Api.Acquisition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class SmartThingsStreamHealthTests
{
    private readonly AcquisitionHealthMonitor monitor = new();
    private readonly Guid id = Guid.NewGuid();
    private const string Temperature = "main/temperatureMeasurement/temperature";
    private const string Motion = "main/motionSensor/motion";
    private SmartThingsStreamHealth Create() => new(TimeProvider.System, Options.Create(new SmartThingsOptions()), monitor);

    [Fact]
    public void ConfirmationsAreIndependentAndMustBeReestablishedAfterAGap()
    {
        var health = Create();
        var now = DateTimeOffset.UtcNow;
        health.SetPoints([new(1, 10, id.ToString(), Temperature), new(1, 20, id.ToString(), Motion),
            new(2, 30, Guid.NewGuid().ToString(), "main/powerMeter/power")]);
        health.Apply(new("connected", now));
        health.Apply(new("stored", now, DeviceId: id, PointKey: Temperature, Value: 21));
        health.Apply(new("stored", now, DeviceId: id, PointKey: Motion, Value: 0));
        Assert.Equal(2, monitor.Get("smartthings")!.Returned.Count);
        health.Disconnect("connection", now);
        health.Apply(new("connected", now.AddSeconds(1)));
        var current = monitor.Get("smartthings")!;
        Assert.Empty(current.Returned);
        Assert.Equal(2, current.Observations.Count);
        var after = health.Snapshot(now.AddDays(1));
        Assert.True(after.Devices[0].Quiet);
        Assert.False(after.Devices[1].Quiet);
        Assert.Equal(30, Assert.Single(after.Devices[1].UnobservedPointIds));
        health.Apply(new("stored", now.AddDays(1), DeviceId: id, PointKey: Motion, Value: 0));
        Assert.False(health.Snapshot(now.AddDays(1)).Devices[0].Quiet);
        Assert.Single(monitor.Get("smartthings")!.Returned);
    }

    [Fact]
    public async Task ReconnectsAfterAuthorizationFailureWithoutManualRestart()
    {
        var health = Create();
        var motion = new SmartThingsMotionMonitor(new ConfigurationBuilder().Build());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var attempts = 0;
        await SmartThingsStreamService.SuperviseAsync(_ =>
        {
            if (++attempts == 1) throw new SmartThingsLocalAuthorizationException("test");
            var now = DateTimeOffset.UtcNow;
            Assert.NotNull(health.Snapshot(now).AuthenticationFailureSince);
            health.Apply(new("connected", now));
            stop.Cancel();
            return Task.CompletedTask;
        }, health, motion, TimeProvider.System, NullLogger.Instance, stop.Token);
        var state = health.Snapshot(DateTimeOffset.UtcNow);
        Assert.True(state.Connected);
        Assert.Null(state.AuthenticationFailureSince);
        Assert.Equal(1, state.ReconnectCount);
        Assert.Equal(TimeSpan.FromSeconds(120), SmartThingsStreamService.RetryDelay(100, 1));
        Assert.Equal(TimeSpan.FromSeconds(1), SmartThingsStreamService.RetryDelay(0, 0));
    }
}
