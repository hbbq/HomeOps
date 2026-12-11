using System.Text;
using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class C2DisplayProjectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 19, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OverviewKeepsScreenValuesAndDropsUnrelatedSourcesAndDetails()
    {
        var history = Enumerable.Range(0, 200).Select(index =>
            new OperationsTrendSample(Now.AddMinutes(index - 200), 18 + index / 100m)).ToArray();
        var temperature = new OperationsMeasurement(10, "Office", "Temperature", "temperature",
            "C", 21m, Now, Now, false, history, Now, Now, "confirmed") { DeviceId = 7 };
        var battery = temperature with { PointId = 11, Kind = "battery", Value = 10m };
        var motion = temperature with { PointId = 12, Kind = "motion", DeviceName = "private-motion" };
        var office = new HomeOperationsData([temperature, battery, motion]);
        var weather = new SmhiWarningsData(
            [new("provider-warning-id", "yellow", "Yellow", "Warning", "Private provider area", Now, Now, Now.AddHours(2))],
            true, Now);
        var issue = new AttentionIssue("sensor-raw-id", "private-episode-id", "battery", "home", "Home", "11", "Office",
            "Low battery · 10%", "warning", Now, Now, Now, "verified", null, null);
        var eventItem = new OperationsEvent("smhi-warning:provider-warning-id:12345", "smhiWarnings", null, "weatherWarning",
            Now, Now, "warning", "Yellow warning", "event");
        var snapshot = new OperationsSnapshot(Now, new Dictionary<string, OperationsSourceSnapshot>
        {
            ["home"] = Source(office),
            ["smhiWarnings"] = Source(weather),
            ["gitComparison"] = Source(new { privateCredential = "not-for-display" })
        }, [], new AttentionProjection([issue], true, 1, [], []) { Activity = [eventItem] });

        var result = C2DisplayProjection.ProjectOverview(snapshot);
        var text = Encoding.UTF8.GetString(result);
        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        var sources = root.GetProperty("sources");
        var home = sources.GetProperty("home");
        var measurements = home.GetProperty("data").GetProperty("measurements");
        var attention = root.GetProperty("attention");
        var warning = sources.GetProperty("smhiWarnings").GetProperty("data").GetProperty("warnings")[0];

        Assert.Equal(Now, root.GetProperty("serverTime").GetDateTimeOffset());
        Assert.Equal("fresh", home.GetProperty("freshness").GetString());
        Assert.Equal(Now, home.GetProperty("lastObservationAt").GetDateTimeOffset());
        Assert.Equal(2, measurements.GetArrayLength());
        Assert.Equal("Office", measurements[0].GetProperty("deviceName").GetString());
        Assert.Equal(21m, measurements[0].GetProperty("value").GetDecimal());
        var retained = measurements[0].GetProperty("history");
        Assert.Equal(48, retained.GetArrayLength());
        Assert.Equal(history[0].Timestamp, retained[0].GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal(history[^1].Timestamp, retained[47].GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal(7, measurements[1].GetProperty("deviceId").GetInt32());
        Assert.Equal("11", attention.GetProperty("issues")[0].GetProperty("entity").GetString());
        Assert.StartsWith("smhi-warning:" + warning.GetProperty("id").GetString() + ":",
            attention.GetProperty("activity")[0].GetProperty("id").GetString());
        Assert.DoesNotContain("gitComparison", text);
        Assert.DoesNotContain("not-for-display", text);
        Assert.DoesNotContain("private-motion", text);
        Assert.DoesNotContain("private-episode-id", text);
        Assert.DoesNotContain("provider-warning-id", text);
        Assert.DoesNotContain("Private provider area", text);
        Assert.DoesNotContain("lastAttemptAt", text);
        Assert.DoesNotContain("lastConfirmedAt", text);
    }

    [Fact]
    public void ClaudeKeepsOverallAndModelMetersAndExcludesDiagnostics()
    {
        var history = Enumerable.Range(0, 200).Select(index => new ClaudeCapacityPoint(
            Now.AddMinutes(index - 200), "five_hour", 10m, Now.AddHours(1), Now.AddHours(-2), 3)).ToArray();
        var window = new ClaudeCapacityWindow("five_hour", "Unused label", 10m, 90m, 300, Now.AddHours(1), "active");
        var data = new ClaudeCapacityData([window, window with { Id = "seven_day", WindowMinutes = 10080 },
            window with { Id = "seven_day_fable", WindowMinutes = 10080 },
            window with { Id = "unneeded-meter" }], [.. history,
            history[0] with { WindowId = "seven_day_fable" }, history[0] with { WindowId = "unneeded-meter" }],
            new(true, 150, 500, 30, "USD"), "raw-freshness-marker");
        var snapshot = new ClaudeCapacitySnapshot(Source(data), new("raw-auth-diagnostic", Now, true, true));

        var result = C2DisplayProjection.ProjectClaude(snapshot);
        var text = Encoding.UTF8.GetString(result);
        using var document = JsonDocument.Parse(result);
        var source = document.RootElement.GetProperty("source");
        var projected = source.GetProperty("data");
        var retained = projected.GetProperty("history");

        Assert.Equal("ready", source.GetProperty("status").GetString());
        var windows = projected.GetProperty("windows");
        Assert.Equal(3, windows.GetArrayLength());
        Assert.Equal(90m, windows[0].GetProperty("remainingPercent").GetDecimal());
        Assert.Equal("seven_day_fable", windows[2].GetProperty("id").GetString());
        Assert.Equal("Fable", windows[2].GetProperty("modelScope").GetString());
        Assert.Equal(Now.AddHours(1), windows[2].GetProperty("resetsAt").GetDateTimeOffset());
        Assert.Equal(129, retained.GetArrayLength());
        Assert.Equal(3, retained[0].GetProperty("segment").GetInt32());
        Assert.Equal("seven_day_fable", retained[128].GetProperty("windowId").GetString());
        Assert.Equal(150, projected.GetProperty("extraUsage").GetProperty("usedMinorUnits").GetInt64());
        Assert.DoesNotContain("unneeded-meter", text);
        Assert.DoesNotContain("Unused label", text);
        Assert.DoesNotContain("raw-freshness-marker", text);
        Assert.DoesNotContain("raw-auth-diagnostic", text);
        Assert.DoesNotContain("diagnostics", text);
        Assert.DoesNotContain("nominalStartAt", text);
    }

    [Fact]
    public void ProfileAndCostFeedUseSameOpaqueAliasKey()
    {
        const string projectId = "proj_providerIdentifier";
        var config = """
            {
              "schemaVersion": 1, "statusHeight": 70, "gap": 8, "padding": 12,
              "presentation": {
                "openAiProjectAliases": { "proj_providerIdentifier": "Display name" },
                "extra": "private-presentation"
              },
              "profiles": [
                { "id": "overview-c2", "columns": [1], "rows": [1], "groups": [], "extra": "private-profile" },
                { "id": "overview-d" }
              ]
            }
            """;
        var project = new OpenAiProjectReport(projectId, projectId, "unknown", [new("USD", 3.5m)], [], [], [], [],
            [new("private-usage-kind", null, null, null, null, null, null, null)]);
        var costs = new OpenAiUsageData([], [], [], [], [], [], [], [], false, "UTC", Now,
            new(true, true, true, true), ["private-diagnostics-section"]) { ProjectReports = [project] };
        var snapshot = new OperationsSnapshot(Now, new Dictionary<string, OperationsSourceSnapshot>
        {
            ["openAiUsage"] = Source(costs)
        }, []);

        var profile = C2DisplayProjection.SerializeProfiles(Encoding.UTF8.GetBytes(config), "overview-c2");
        var result = C2DisplayProjection.ProjectOverview(snapshot);
        using var profileDocument = JsonDocument.Parse(profile);
        using var feedDocument = JsonDocument.Parse(result);
        var profiles = profileDocument.RootElement.GetProperty("profiles");
        var aliases = profileDocument.RootElement.GetProperty("presentation").GetProperty("openAiProjectAliases");
        var report = feedDocument.RootElement.GetProperty("sources").GetProperty("openAiUsage").GetProperty("data")
            .GetProperty("projectReports")[0];

        Assert.Equal(1, profiles.GetArrayLength());
        Assert.Equal("overview-c2", profiles[0].GetProperty("id").GetString());
        Assert.Equal("Display name", aliases.GetProperty(report.GetProperty("id").GetString()!).GetString());
        Assert.Equal(3.5m, report.GetProperty("today")[0].GetProperty("amount").GetDecimal());
        var profileText = Encoding.UTF8.GetString(profile);
        Assert.DoesNotContain(projectId, profileText);
        Assert.DoesNotContain("private-presentation", profileText);
        Assert.DoesNotContain("private-profile", profileText);
        var text = Encoding.UTF8.GetString(result);
        Assert.DoesNotContain(projectId, text);
        Assert.DoesNotContain("private-usage-kind", text);
        Assert.DoesNotContain("private-diagnostics-section", text);
        Assert.DoesNotContain("amountExact", text);
    }

    private static OperationsSourceSnapshot Source(object data) =>
        new("ready", "online", "fresh", Now, Now, Now, Now, data);
}
