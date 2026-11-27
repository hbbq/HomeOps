using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class WindowsOperationsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 17, 17, 0, TimeSpan.Zero);

    [Fact]
    public void NetworkRatesRejectMissingOrReplacedInterfacesAndCounterResets()
    {
        var old = new Dictionary<string, WindowsNetworkCounter> { ["one"] = new(20, 30) };
        var current = new Dictionary<string, WindowsNetworkCounter> { ["one"] = new(120, 230) };
        var elapsed = TimeSpan.FromSeconds(10);
        Assert.Equal(new WindowsNetwork(10, 20, 1), WindowsNetworkCounters.Calculate(old, current, elapsed));
        Assert.Null(WindowsNetworkCounters.Calculate(null, current, elapsed));
        current["one"] = new(19, 230);
        Assert.Null(WindowsNetworkCounters.Calculate(old, current, elapsed));
        current.Clear();
        current["replacement"] = new(1230, 230);
        Assert.Null(WindowsNetworkCounters.Calculate(old, current, elapsed));
    }

    [Fact]
    public void GpuReportsBusiestEngineAcrossProcessesAndDoesNotSumIndependentEngines()
    {
        Assert.Equal(62, WindowsPerformanceCounters.EngineLoad(
        [
            ("pid_100_luid_0x0_0x01_phys_0_eng_1_engtype_3D", 30d),
            ("pid_101_luid_0x0_0x01_phys_0_eng_1_engtype_3D", 32d),
            ("pid_102_luid_0x0_0x01_phys_0_eng_2_engtype_Copy", 50d),
            ("pid_103_luid_0x0_0x02_phys_0_eng_1_engtype_3D", 40d)
        ]));
        Assert.Null(WindowsPerformanceCounters.EngineLoad([("unrecognized", 50)]));
    }

    [Fact]
    public void ProcessIdentityDoesNotTreatReusedPidAsTheSameServiceRoot()
    {
        var root = new WindowsServiceRoot("homeops", 42, Now);
        Assert.True(WindowsProcessResources.MatchesIdentity(root, Now.AddMicroseconds(1)));
        Assert.False(WindowsProcessResources.MatchesIdentity(root, Now.AddMilliseconds(5)));
        Assert.False(WindowsProcessResources.MatchesIdentity(root, Now.AddMinutes(1)));
    }

    [Fact]
    public void ResourceHistorySurvivesHomeOpsRestartAndRecordsOneObservedReboot()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            WindowsResourceHistory Open() => new("windows.json", directory.FullName, NullLogger.Instance);
            var history = Open();
            Assert.Null(history.Observe(Now, 3600, null, 30, null, null, null, []));
            Assert.Null(history.Observe(Now.AddMinutes(6), 3960, 40, 40, null, null, null, []));
            history = Open();
            Assert.Null(history.Observe(Now.AddMinutes(7), 4020, 50, null, null, null, null, []));
            var hour = Assert.Single(history.Resources);
            Assert.Equal(Now.AddMinutes(-17), hour.Timestamp);
            Assert.Equal(2, hour.CpuPercent.Observations);
            Assert.Equal(45, hour.CpuPercent.Value);
            Assert.Equal(35, hour.MemoryPercent.Value);
            Assert.Empty(history.BootHistory);

            var restart = history.Observe(Now.AddMinutes(8), 30, null, 20, null, null, null, []);
            Assert.Equal("systemRestarted", restart?.Type);
            Assert.Null(restart?.SourceTime);
            Assert.Equal(Now.AddMinutes(8), restart?.ObservedAt);
            history = Open();
            Assert.Null(history.Observe(Now.AddMinutes(9), 90, 30, 25, null, null, null, []));
            Assert.Single(history.BootHistory);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void ResourceWarningsRequireContinuousEvidenceAndClearWithHysteresis()
    {
        var warnings = new WindowsResourceWarnings();
        Assert.Empty(warnings.Observe(Now, 60, 10, null, []));
        Assert.Empty(warnings.Observe(Now.AddMinutes(1), 60, 100, null, []));
        Assert.Empty(warnings.Observe(Now.AddMinutes(2), 60, null, null, []));
        for (var minute = 3; minute < 8; minute++)
        {
            Assert.Empty(warnings.Observe(Now.AddMinutes(minute), 60, 96, null, []));
        }
        Assert.Equal("resourceWarning", Assert.Single(warnings.Observe(Now.AddMinutes(8), 60, 96, null, [])).Type);
        Assert.Empty(warnings.Observe(Now.AddMinutes(9), 60, 85, null, []));
        for (var minute = 10; minute < 15; minute++)
        {
            Assert.Empty(warnings.Observe(Now.AddMinutes(minute), 60, 75, null, []));
        }
        Assert.Equal("resourceRecovered", Assert.Single(warnings.Observe(Now.AddMinutes(15), 60, 75, null, [])).Type);
    }
}
