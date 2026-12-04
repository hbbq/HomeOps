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
        Assert.Equal(new CodexSummaryCounts(3, 3, 2, true), counts);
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
        Assert.DoesNotContain("private-", display.RootElement.GetRawText());
        using var c2 = JsonDocument.Parse(C2DisplayProjection.ProjectOverview(snapshot));
        Assert.False(c2.RootElement.TryGetProperty("codexMonitor", out _));
    }

    private static CodexLiveThread Thread(string id, string? parent, string relation, string activity, string status = "active")
    {
        var evidence = new CodexEvidence("appServer", Now, null, "fresh");
        return new(id, parent, relation, "private-project", "/root/private-agent", "private-name", "private-role",
            Now, null, new(status, evidence), new(activity, evidence), new("observed", evidence), null, null, null,
            null, evidence, [new("spawn", "private-task", Now, evidence)], "D:/private-path", new("private-title", evidence));
    }
}
