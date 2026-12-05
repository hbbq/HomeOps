using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexDeveloperSummaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static CodexSourceHealth App => new("appServer", "healthy", Now, null);

    [Fact]
    public void ConfirmedZeroIsAvailableOnlyInTheObservedScope()
    {
        var counts = CodexSummaryCounts.Count([]);
        var complete = counts.ForDeveloper(App, true, true);
        Assert.Equal(new CodexDeveloperSummary(0, 0, 0, "observedScope", Now, Now.AddSeconds(18)), complete);
        var partial = counts.ForDeveloper(App, true, false);
        Assert.Equal(new CodexDeveloperSummary(null, null, null, "partial", Now, Now.AddSeconds(18)), partial);
        Assert.Equal(CodexDeveloperSummary.Unknown, counts.ForDeveloper(null, false, false));
    }

    [Fact]
    public void DeduplicatesRootsAndAgentsWhileSeparatingAgentWaitFromUserWait()
    {
        var extra = Thread("second-approval", "second", "subagent", "waitingOnApproval");
        var counts = CodexSummaryCounts.Count([
            Thread("first", null, "root", "waitingOnUserInput"),
            Thread("child", "first", "subagent", "waitingOnAgent"),
            Thread("nested", "child", "subagent", "waitingOnApproval"),
            Thread("second", null, "root", "none", "idle"),
            extra, extra,
            Thread("third", null, "root", "waitingOnAgent"),
            Thread("idle", "third", "subagent", "waitingOnApproval", "idle"),
            Thread("detached", null, "unknown", "running", "notLoaded")
        ]);
        Assert.Equal(3, counts.ActiveSessions);
        Assert.Equal(3, counts.ActiveAgents);
        Assert.Equal(2, counts.InputSessions);
        Assert.True(counts.IdentityComplete);
    }

    [Fact]
    public void PartialIdentityKeepsConfirmedCountsAndDoesNotInventInputSessions()
    {
        var counts = CodexSummaryCounts.Count([
            Thread("root", null, "root", "waitingOnAgent"),
            Thread("orphan", "missing", "subagent", "waitingOnUserInput"),
            Thread("unknown", null, "unknown", "running")
        ]);
        var partial = counts.ForDeveloper(App, true, true);
        Assert.Equal(1, partial.ActiveSessions);
        Assert.Equal(1, partial.ActiveAgents);
        Assert.Null(partial.InputSessions);
        Assert.Equal("partial", partial.Coverage);

        // A feed response never represents an expired runtime reading as current.
        var stale = partial.At(Now.AddSeconds(6));
        Assert.Null(stale.ActiveAgents);
        Assert.Equal("unknown", stale.Coverage);
        Assert.Equal(Now, stale.ObservedAt);
        Assert.Null(stale.FreshUntil);
        Assert.Empty(stale.WaitingSessions);
        Assert.Null(counts.ForDeveloper(App, false, true).ActiveSessions);
    }

    [Fact]
    public void DeveloperFeedAllowsOnlyAggregatesAndOtherProfilesKeepTheirContract()
    {
        var counts = CodexSummaryCounts.Count([Thread("private-parent", null, "root", "waitingOnApproval")]);
        var summary = counts.ForDeveloper(App, true, true);
        var snapshot = new HomeOps.Api.Operations.OperationsSnapshot(Now, new Dictionary<string, HomeOps.Api.Operations.OperationsSourceSnapshot>(), []);
        using var display = JsonDocument.Parse(DeveloperDisplayProjection.ProjectOverview(snapshot, codexMonitor: summary));
        var section = display.RootElement.GetProperty("codexMonitor");
        Assert.Equal(new[] { "activeAgents", "activeSessions", "coverage", "freshUntil", "inputSessions", "observedAt" },
            section.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, section.GetProperty("inputSessions").GetInt32());
        Assert.False(display.RootElement.TryGetProperty("contextualPanels", out _));
        Assert.DoesNotContain("private-", display.RootElement.GetRawText());
        using var c2 = JsonDocument.Parse(C2DisplayProjection.ProjectOverview(snapshot));
        Assert.False(c2.RootElement.TryGetProperty("codexMonitor", out _));
    }

    [Fact]
    public void InputPanelUsesTheCounterPopulationAndOrdersReliableWaitsFirst()
    {
        var threads = new[]
        {
            Thread("newer", null, "root", "waitingOnUserInput") with { Project = "HomeOps" },
            Thread("first", null, "root", "none", "idle"),
            Thread("first-child", "first", "subagent", "waitingOnApproval"),
            Thread("other-first-child", "first", "subagent", "waitingOnUserInput"),
            Thread("unknown", null, "root", "waitingOnApproval"),
            Thread("orphan", "missing", "subagent", "waitingOnUserInput"),
            Thread("agent-only", null, "root", "waitingOnAgent"),
            Thread("agent", "agent-only", "subagent", "waitingOnAgent")
        };
        threads[0] = WaitAt(threads[0], Now.AddMinutes(-2));
        threads[2] = WaitAt(threads[2], Now.AddMinutes(-3));
        threads[3] = WaitAt(threads[3], Now.AddMinutes(-5));
        threads[4] = WaitAt(threads[4], Now.AddMinutes(1)) with
        {
            Project = "D:/private-path",
            Title = new("private-prompt-preview", new("sqlitePreview", Now, null, "fresh"))
        };
        var counts = CodexSummaryCounts.Count(threads);
        var summary = counts.ForDeveloper(App, true, true);
        var snapshot = new HomeOps.Api.Operations.OperationsSnapshot(Now,
            new Dictionary<string, HomeOps.Api.Operations.OperationsSourceSnapshot>(), []);
        using var display = JsonDocument.Parse(DeveloperDisplayProjection.ProjectOverview(snapshot, contextualLayout: "c", codexMonitor: summary));
        var root = display.RootElement;
        var panel = Assert.Single(root.GetProperty("contextualPanels").EnumerateArray());
        Assert.Equal("codex-waiting-for-input", panel.GetProperty("kind").GetString());
        var content = panel.GetProperty("content");
        Assert.Equal(3, content.GetProperty("count").GetInt32());
        Assert.Equal(root.GetProperty("codexMonitor").GetProperty("inputSessions").GetInt32(), content.GetProperty("count").GetInt32());
        var sessions = content.GetProperty("sessions");
        Assert.Equal(3, sessions.GetArrayLength());
        Assert.Equal(Now.AddMinutes(-5), sessions[0].GetProperty("waitingSince").GetDateTimeOffset());
        Assert.Equal(Now.AddMinutes(-2), sessions[1].GetProperty("waitingSince").GetDateTimeOffset());
        Assert.Equal("HomeOps", sessions[1].GetProperty("project").GetString());
        Assert.Equal("private-title", sessions[1].GetProperty("title").GetString());
        Assert.Equal(JsonValueKind.Null, sessions[2].GetProperty("title").ValueKind);
        Assert.Equal(JsonValueKind.Null, sessions[2].GetProperty("project").ValueKind);
        Assert.Equal(JsonValueKind.Null, sessions[2].GetProperty("waitingSince").ValueKind);
        foreach (var session in sessions.EnumerateArray())
            Assert.Equal(new[] { "project", "title", "waitingSince" },
                session.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("private-prompt-preview", panel.GetRawText());
        Assert.DoesNotContain("private-task", panel.GetRawText());
        Assert.DoesNotContain("private-path", panel.GetRawText());
    }

    private static CodexLiveThread WaitAt(CodexLiveThread thread, DateTimeOffset since) =>
        thread with { Activity = thread.Activity with { Evidence = thread.Activity.Evidence with { EventAt = since } } };

    private static CodexLiveThread Thread(string id, string? parent, string relation, string activity, string status = "active")
    {
        var evidence = new CodexEvidence("appServer", Now, null, "fresh");
        return new(id, parent, relation, "private-project", "/root/private-agent", "private-name", "private-role",
            Now.AddHours(-1), null, new(status, evidence), new(activity, evidence), new("observed", evidence), null, null, null,
            null, evidence, [new("spawn", "private-task", Now, evidence)], "D:/private-path", new("private-title", evidence));
    }
}
