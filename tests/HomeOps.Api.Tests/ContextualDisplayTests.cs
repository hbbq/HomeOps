using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ContextualDisplayTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DefaultAndIdleProjectionKeepTheExistingFeedShape()
    {
        var baseline = DeveloperDisplayProjection.ProjectOverview(new(Start, new Dictionary<string, OperationsSourceSnapshot>(), []));
        Assert.Equal(baseline, Project(Printer(), Start, layout: null));
        Assert.Equal(baseline, Project(Printer() with { State = "idle", RunId = null }, Start));
        Assert.Equal(baseline, Project(Printer() with { ConsecutiveActiveObservations = 1 }, Start));
        Assert.Equal(baseline, Project(Printer() with { State = "completed" }, Start));
    }

    [Fact]
    public void ActiveProjectionHasABoundedLeaseAndOnlyDisplayFields()
    {
        using var document = JsonDocument.Parse(Project(Printer() with { ActionCode = 319, StageEvidence = "internal evidence" }, Start));
        Assert.Equal("b", document.RootElement.GetProperty("contextualLayout").GetString());
        var panel = Assert.Single(document.RootElement.GetProperty("contextualPanels").EnumerateArray());
        Assert.Equal("snapmaker-u1", panel.GetProperty("kind").GetString());
        Assert.Equal("fresh", panel.GetProperty("freshness").GetString());
        Assert.Equal(Start.AddSeconds(20), panel.GetProperty("freshUntil").GetDateTimeOffset());
        Assert.Equal(Start.AddSeconds(60), panel.GetProperty("expiresAt").GetDateTimeOffset());
        var content = panel.GetProperty("content");
        Assert.Equal("Model.gcode", content.GetProperty("jobName").GetString());
        Assert.False(content.TryGetProperty("stageEvidence", out _));
        Assert.False(content.TryGetProperty("actionCode", out _));
    }

    [Fact]
    public void InputPanelClearsIndependentlyOfThePrinter()
    {
        var summary = new CodexDeveloperSummary(1, 0, 1, "observedScope", Start, Start.AddSeconds(18))
        {
            WaitingSessions = [new("Fix display", "HomeOps", null)]
        };
        var printer = Printer();
        using var waiting = JsonDocument.Parse(Project(printer, Start, codex: summary));
        var panels = waiting.RootElement.GetProperty("contextualPanels");
        Assert.Equal(new[] { "snapmaker-u1", "codex-waiting-for-input" },
            panels.EnumerateArray().Select(panel => panel.GetProperty("kind").GetString()));
        Assert.Equal(summary.FreshUntil, panels[1].GetProperty("expiresAt").GetDateTimeOffset());

        var cleared = summary with { InputSessions = 0, WaitingSessions = [] };
        using var done = JsonDocument.Parse(Project(printer, Start.AddSeconds(1), codex: cleared));
        using var expired = JsonDocument.Parse(Project(printer, Start.AddSeconds(6), codex: summary.At(Start.AddSeconds(6))));
        Assert.Equal("snapmaker-u1", Assert.Single(done.RootElement.GetProperty("contextualPanels").EnumerateArray())
            .GetProperty("kind").GetString());
        Assert.Equal("snapmaker-u1", Assert.Single(expired.RootElement.GetProperty("contextualPanels").EnumerateArray())
            .GetProperty("kind").GetString());
    }

    [Fact]
    public void PrinterFailureDoesNotAgeTheOverviewAndExpiredLeaseRemovesThePanel()
    {
        var printer = Printer();
        using var stale = JsonDocument.Parse(Project(printer, Start.AddSeconds(6), online: false));
        var panel = Assert.Single(stale.RootElement.GetProperty("contextualPanels").EnumerateArray());
        Assert.Equal("stale", panel.GetProperty("freshness").GetString());
        Assert.Equal(Start.AddSeconds(6), stale.RootElement.GetProperty("serverTime").GetDateTimeOffset());
        using var expired = JsonDocument.Parse(Project(printer, Start.AddMinutes(1), online: false));
        Assert.False(expired.RootElement.TryGetProperty("contextualPanels", out _));
    }

    [Theory]
    [InlineData("cleaning", 50)]
    [InlineData("returning", 50)]
    [InlineData("paused", 50)]
    [InlineData("error", 100)]
    public void VacuumPanelProjectsOnlyItsDisplayDataWithABoundedLease(string state, int priority)
    {
        var vacuum = new RoborockTelemetry(state, 92, 394, 7.62, "Standard", null, null, Start);
        using var display = JsonDocument.Parse(Project(Printer(), Start, vacuum: vacuum));
        var panels = display.RootElement.GetProperty("contextualPanels");
        Assert.Equal("snapmaker-u1", panels[0].GetProperty("kind").GetString());
        var panel = panels[1];
        Assert.Equal("roborock-s5", panel.GetProperty("kind").GetString());
        Assert.Equal(priority, panel.GetProperty("priority").GetInt32());
        Assert.Equal(Start.AddSeconds(35), panel.GetProperty("expiresAt").GetDateTimeOffset());
        var content = panel.GetProperty("content");
        Assert.Equal(state, content.GetProperty("state").GetString());
        Assert.Equal(92, content.GetProperty("batteryPercent").GetInt32());
        Assert.Equal(7.62, content.GetProperty("cleanedAreaM2").GetDouble());
        Assert.Equal(JsonValueKind.Null, content.GetProperty("map").ValueKind);
        Assert.False(content.TryGetProperty("progress", out _));
        Assert.False(content.TryGetProperty("eta", out _));

        using var stale = JsonDocument.Parse(Project(Printer(), Start.AddSeconds(22), vacuum: vacuum));
        Assert.Equal("stale", stale.RootElement.GetProperty("contextualPanels")[1].GetProperty("freshness").GetString());
        using var expired = JsonDocument.Parse(Project(Printer(), Start.AddSeconds(35), vacuum: vacuum));
        Assert.Equal(1, expired.RootElement.GetProperty("contextualPanels").GetArrayLength());
        using var docked = JsonDocument.Parse(Project(Printer(), Start, vacuum: vacuum with { State = "charging" }));
        Assert.Equal(1, docked.RootElement.GetProperty("contextualPanels").GetArrayLength());
    }

    [Theory]
    [InlineData("completed", 90)]
    [InlineData("cancelled", 90)]
    [InlineData("error", 180)]
    public void TerminalExpiryUsesFirstOutcomeEvenWhenThePrinterKeepsReportingIt(string state, int seconds)
    {
        var nearExpiry = Start.AddSeconds(seconds - 1);
        var printer = Printer() with { State = state, ObservedAt = nearExpiry, TerminalAt = Start };
        using var visible = JsonDocument.Parse(Project(printer, nearExpiry));
        var panel = Assert.Single(visible.RootElement.GetProperty("contextualPanels").EnumerateArray());
        Assert.Equal(Start.AddSeconds(seconds), panel.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal(state == "error" ? 100 : 50, panel.GetProperty("priority").GetInt32());

        using var expired = JsonDocument.Parse(Project(printer, Start.AddSeconds(seconds)));
        Assert.False(expired.RootElement.TryGetProperty("contextualPanels", out _));
    }

    private static U1Telemetry Printer() =>
        new("printing", "fixture-run", "Model.gcode", Start, null, "Model layer", null, null, null,
            1, 100, [], new(50, 60), [], null, new()) { ConsecutiveActiveObservations = 2 };

    private static byte[] Project(U1Telemetry printer, DateTimeOffset now, string? layout = "b", bool online = true,
        CodexDeveloperSummary? codex = null, RoborockTelemetry? vacuum = null)
    {
        var sources = new Dictionary<string, OperationsSourceSnapshot>
        {
            [U1OperationsSource.SourceKey] = new(online ? "ready" : "offline", online ? "online" : "offline",
                "fresh", now, printer.ObservedAt, printer.ObservedAt, printer.ObservedAt, printer)
        };
        if (vacuum is not null)
            sources[RoborockOperationsSource.SourceKey] = new("ready", "online", "fresh",
                now, vacuum.ObservedAt, vacuum.ObservedAt, vacuum.ObservedAt, vacuum);
        return DeveloperDisplayProjection.ProjectOverview(new(now, sources, []), contextualLayout: layout, codexMonitor: codex);
    }
}
