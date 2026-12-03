using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DisplayManagementConfigurationTests
{
    private static readonly DisplayManagedSettings Kontor = new(
        "overview-c2", "192.168.10.2", 54119, "192.168.10.3",
        "a01ffa26-2f04-46e7-9e4f-2a7f68a0a9ef", "Kontor",
        "d58f6531-4d08-410a-87b4-9f48673c2ce0", "main/motionSensor/motion", 1800);

    [Fact]
    public void UneditedLegacyConfigurationMapsToDefaultWithoutStartupOverrides()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var catalog = management.Catalog();
        var slot = Assert.Single(catalog.Displays);

        Assert.Equal("default", catalog.ActiveId);
        Assert.Equal("ready", catalog.ConfigurationState);
        Assert.True(slot.Active);
        Assert.Equal("Kontor", slot.Name);
        Assert.Equal(Kontor, slot.LiveSettings);
        Assert.Equal(Kontor, slot.Settings);
        Assert.False(slot.RestartRequired);
        Assert.Collection(catalog.Profiles,
            profile => Assert.Equal(new("overview-c2", "Overview C2"), profile),
            profile => Assert.Equal(new("developer-overview", "Developer Overview"), profile));
        Assert.Empty(management.StartupOverrides);
        Assert.True(management.RequiresMotionSensor(slot.Id));
        Assert.Equal("true", bootstrap["PhysicalDisplay:Enabled"]);
        Assert.Equal("auto", bootstrap["PhysicalDisplay:Presence:Mode"]);
    }

    [Fact]
    public void DeveloperOverviewSelectionPreservesTheExistingDisplayAndPresenceSettings()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var updated = Kontor with { Profile = "developer-overview" };

        Assert.Equal(new("saved", true), management.Save("default", updated));
        Assert.Equal(Kontor, Assert.Single(management.Catalog().Displays).LiveSettings);

        var reloaded = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var live = Assert.Single(reloaded.Catalog().Displays);
        Assert.Equal(updated, live.LiveSettings);
        Assert.False(live.RestartRequired);
        Assert.DoesNotContain(reloaded.StartupOverrides, item => item.Key.EndsWith(":Mode", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidEditIsPendingUntilReloadAndOnlyOverridesEditableKeys()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var updated = Kontor with { OffDelaySeconds = 1200 };

        Assert.Equal(new("saved", true), management.Save("default", updated));
        Assert.Equal(new("unchanged", true), management.Save("default", updated));

        var pending = Assert.Single(management.Catalog().Displays);
        Assert.Equal(updated, pending.Settings);
        Assert.Equal(Kontor, pending.LiveSettings);
        Assert.True(pending.RestartRequired);
        Assert.Empty(management.StartupOverrides);

        var reloaded = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var live = Assert.Single(reloaded.Catalog().Displays);
        Assert.Equal(updated, live.LiveSettings);
        Assert.False(live.RestartRequired);

        var effective = new ConfigurationBuilder().AddConfiguration(bootstrap)
            .AddInMemoryCollection(reloaded.StartupOverrides).Build();
        Assert.Equal("1200", effective["PhysicalDisplay:Presence:OffDelaySeconds"]);
        Assert.Equal("auto", effective["PhysicalDisplay:Presence:Mode"]);
        Assert.Equal("true", effective["PhysicalDisplay:Presence:Enabled"]);
        Assert.Equal("true", effective["PhysicalDisplay:Controller:Enabled"]);
        Assert.Equal(Path.GetFullPath("python.exe"), effective["PhysicalDisplay:Controller:PythonPath"]);
        Assert.Equal("true", effective["PhysicalDisplay:Power:Enabled"]);
        Assert.Equal("en-GB", effective["PhysicalDisplay:Power:Language"]);
        Assert.DoesNotContain("PythonPath", File.ReadAllText(root.File));
        Assert.DoesNotContain("approval-token", File.ReadAllText(root.File));
    }

    [Fact]
    public void InactiveSlotSavesIndependentlyAndOnlyTrustedHostSelectionAppliesIt()
    {
        using var root = new StoreRoot();
        var workshop = Kontor with { ReceiverAddress = "192.168.10.5", ReceiverName = "Workshop", Port = 54120 };
        var workshopOverride = workshop with { ReceiverName = "Workshop Display", OffDelaySeconds = 900 };
        var bootstrap = Bootstrap(workshop);
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);

        Assert.Equal(new("saved", false), management.Save("workshop", workshopOverride));
        Assert.Null(management.Catalog().Displays.Single(slot => slot.Id == "workshop").LiveSettings);
        Assert.Equal(new("unknown-display", false, "Select a configured display."), management.Save("../unconfigured", workshopOverride));

        var unchanged = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        Assert.Equal(Kontor, unchanged.Catalog().Displays.Single(slot => slot.Active).LiveSettings);
        Assert.Empty(unchanged.StartupOverrides);

        bootstrap["PhysicalDisplay:ActiveDisplayId"] = "workshop";
        var selected = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        Assert.Equal("workshop", selected.ActiveId);
        Assert.Equal(workshopOverride, selected.Catalog().Displays.Single(slot => slot.Active).LiveSettings);
        Assert.Equal("192.168.10.5", selected.StartupOverrides.Single(item => item.Key == "PhysicalDisplay:ReceiverAddress").Value);
        Assert.DoesNotContain(selected.StartupOverrides, item => item.Key.EndsWith(":Enabled", StringComparison.Ordinal));
    }

    [Fact]
    public void SavingOriginalSettingsCancelsPendingChange()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        Assert.True(management.Save("default", Kontor with { OffDelaySeconds = 1200 }).RestartRequired);

        Assert.Equal(new("saved", false), management.Save("default", Kontor));
        Assert.False(Assert.Single(management.Catalog().Displays).RestartRequired);

        var reloaded = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        Assert.Empty(reloaded.StartupOverrides);
        Assert.Equal(Kontor, Assert.Single(reloaded.Catalog().Displays).LiveSettings);
    }

    [Fact]
    public void InvalidDeliveryOrProviderSettingsDoNotCreatePendingState()
    {
        using var root = new StoreRoot();
        var management = DisplayManagementConfiguration.Load(Bootstrap(), root.Path);
        var invalid = new[]
        {
            Kontor with { Profile = "overview-d" },
            Kontor with { Port = 0 },
            Kontor with { Port = 65536 },
            Kontor with { ReceiverAddress = Kontor.ListenAddress },
            Kontor with { ReceiverAddress = "192.168.010.3" },
            Kontor with { ReceiverAddress = "8.8.8.8" },
            Kontor with { ListenAddress = "127.0.0.1" },
            Kontor with { ListenAddress = "::ffff:192.168.10.2" },
            Kontor with { ReceiverName = "-unverified" },
            Kontor with { ReceiverName = "room  display" },
            Kontor with { ReceiverName = "room's display" },
            Kontor with { ReceiverName = "room\ndisplay" },
            Kontor with { ReceiverId = Guid.Empty.ToString() },
            Kontor with { SensorDeviceId = null, SensorPointKey = null },
            Kontor with { SensorDeviceId = "not-a-provider-id" },
            Kontor with { SensorPointKey = "main/switch/switch" },
            Kontor with { OffDelaySeconds = 0 },
            Kontor with { OffDelaySeconds = 86401 }
        };

        foreach (var settings in invalid)
        {
            var result = management.Save("default", settings);
            Assert.Equal("invalid-settings", result.Outcome);
            Assert.NotNull(result.Message);
            Assert.False(result.RestartRequired);
        }

        Assert.False(File.Exists(root.File));
        Assert.Equal(Kontor, Assert.Single(management.Catalog().Displays).Settings);
    }

    [Fact]
    public void PresenceDisabledAllowsAnUnconfiguredSensorPair()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        bootstrap["PhysicalDisplay:Presence:Enabled"] = "false";
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var settings = Kontor with { SensorDeviceId = null, SensorPointKey = null };

        Assert.False(management.RequiresMotionSensor("default"));
        Assert.Equal(new("saved", true), management.Save("default", settings));

        var reloaded = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        var effective = new ConfigurationBuilder().AddConfiguration(bootstrap)
            .AddInMemoryCollection(reloaded.StartupOverrides).Build();
        Assert.Null(effective["PhysicalDisplay:Presence:SensorDeviceId"]);
        Assert.Null(effective["PhysicalDisplay:Presence:SensorPointKey"]);
        Assert.Equal("false", effective["PhysicalDisplay:Presence:Enabled"]);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":2,\"displays\":{}}")]
    [InlineData("{\"version\":1,\"version\":1,\"displays\":{}}")]
    [InlineData("{\"version\":1,\"displays\":{},\"shellCommand\":\"forbidden\"}")]
    public void InvalidStoredSettingsDisablePhysicalStartupAndRemainAvailableForRecovery(string contents)
    {
        using var root = new StoreRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(root.File)!);
        File.WriteAllText(root.File, contents);

        var management = DisplayManagementConfiguration.Load(Bootstrap(), root.Path);

        Assert.Equal("invalid-store", management.Catalog().ConfigurationState);
        Assert.Null(Assert.Single(management.Catalog().Displays).LiveSettings);
        Assert.Equal("false", management.StartupOverrides.Single(item => item.Key == "PhysicalDisplay:Enabled").Value);
        Assert.Equal("store-unavailable", management.Save("default", Kontor with { OffDelaySeconds = 1200 }).Outcome);
        Assert.Equal(contents, File.ReadAllText(root.File));
    }

    [Fact]
    public void UnknownActiveSlotCannotFallBackToExistingDisplay()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        bootstrap["PhysicalDisplay:ActiveDisplayId"] = "unconfigured";
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);

        Assert.Null(management.ActiveId);
        Assert.Equal("invalid-active-display", management.Catalog().ConfigurationState);
        Assert.False(Assert.Single(management.Catalog().Displays).Active);
        Assert.Equal("false", management.StartupOverrides.Single(item => item.Key == "PhysicalDisplay:Enabled").Value);
    }

    [Fact]
    public void IncompleteNamedActiveSlotIsEditableAndCannotInheritLegacyTarget()
    {
        using var root = new StoreRoot();
        var bootstrap = Bootstrap();
        bootstrap["PhysicalDisplay:ActiveDisplayId"] = "workshop";
        bootstrap["PhysicalDisplay:Devices:workshop:Controller:ReceiverName"] = "Workshop";
        var management = DisplayManagementConfiguration.Load(bootstrap, root.Path);
        Assert.Equal("invalid-active-settings", management.Catalog().ConfigurationState);
        Assert.Null(management.Catalog().Displays.Single(slot => slot.Active).LiveSettings);
        Assert.DoesNotContain(management.StartupOverrides, item => item.Key == "PhysicalDisplay:ReceiverAddress");

        var repaired = Kontor with { ReceiverAddress = "192.168.10.5", ReceiverName = "Workshop" };
        Assert.Equal(new("saved", true), management.Save("workshop", repaired));
        Assert.Equal(repaired, DisplayManagementConfiguration.Load(bootstrap, root.Path).Catalog()
            .Displays.Single(slot => slot.Active).LiveSettings);
    }

    [Fact]
    public void FailedAtomicReplacementLeavesPendingAndLiveUnchanged()
    {
        using var root = new StoreRoot();
        var management = DisplayManagementConfiguration.Load(Bootstrap(), root.Path);
        Directory.CreateDirectory(root.File);

        Assert.Equal("store-unavailable", management.Save("default", Kontor with { OffDelaySeconds = 1200 }).Outcome);

        var slot = Assert.Single(management.Catalog().Displays);
        Assert.Equal(Kontor, slot.Settings);
        Assert.Equal(Kontor, slot.LiveSettings);
        Assert.False(slot.RestartRequired);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(root.File)!));
    }

    private static IConfigurationRoot Bootstrap(DisplayManagedSettings? workshop = null)
    {
        var values = new Dictionary<string, string?>(Kontor.Overrides(), StringComparer.OrdinalIgnoreCase)
        {
            ["PhysicalDisplay:Enabled"] = "true",
            ["PhysicalDisplay:Controller:Enabled"] = "true",
            ["PhysicalDisplay:Controller:PythonPath"] = Path.GetFullPath("python.exe"),
            ["PhysicalDisplay:Power:Enabled"] = "true",
            ["PhysicalDisplay:Power:Language"] = "en-GB",
            ["PhysicalDisplay:Presence:Enabled"] = "true",
            ["PhysicalDisplay:Presence:Mode"] = "auto",
            ["SmartThings:AccessToken"] = "approval-token"
        };
        if (workshop is not null)
        {
            foreach (var (key, value) in workshop.Overrides())
                values["PhysicalDisplay:Devices:workshop:" + key["PhysicalDisplay:".Length..]] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class StoreRoot : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("homeops-display-settings-");

        public string Path => _root.FullName;
        public string File => System.IO.Path.Combine(Path, "BQ", "HomeOps", "PhysicalDisplay", "configuration.v1.json");

        public void Dispose()
        {
            // The test only creates its private configuration file and its temporary sibling.
            var directory = System.IO.Path.GetDirectoryName(File)!;
            foreach (var file in Directory.Exists(directory) ? Directory.GetFiles(directory) : [])
                System.IO.File.Delete(file);
            if (Directory.Exists(File))
                Directory.Delete(File);
            while (directory != _root.FullName)
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory);
                directory = System.IO.Path.GetDirectoryName(directory)!;
            }
            _root.Delete();
        }
    }
}
