using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexCompactMonitorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:00:00Z");

    [Fact]
    public void RetainsLatestRunAgentsAndExcludesOlderCompletedAgentsWithStableOrdering()
    {
        var root = Record("root", null, -10, -1);
        var rows = new[] { root, Record("second", null, -9, null),
            Record("old", "root", -20, -15), Record("done", "root", -8, -2),
            Record("waiting", "root", -7, null), Record("working", "root", -6, null),
            Record("reused", "root", -30, -1) with { CreatedAt = Now.AddDays(-2) } };
        var runtime = new CodexDaemonBatch(new()
        {
            ["second"] = new("active", []), ["waiting"] = new("active", ["waitingOnApproval"]),
            ["working"] = new("active", [])
        }, true);
        var logs = new CodexRolloutBatch(new()
        {
            ["root"] = new(root.Turn, null, null, null, null, null, null, null, null, null,
                [new("root", "reused", null, "followup", null, Now.AddMinutes(-5))], true, Now)
        }, true);
        var first = Project(rows, runtime, logs);
        var second = Project(rows.Reverse().Select(row => row with { UpdatedAt = Now }).ToArray(), runtime, logs);
        Assert.Equal(2, first.Length);
        Assert.All(first, session => Assert.Equal("HomeOps", session.Project));
        var session = first.Single(item => item.Id == Id("root"));
        Assert.True(session.Active);
        Assert.Equal(new[] { Id("waiting"), Id("working"), Id("reused"), Id("done") }, session.Agents.Select(row => row.Id));
        Assert.Equal("completed", session.Row.Status);
        Assert.Equal("waitingOnApproval", session.Agents[0].Status);
        Assert.Equal("Zeno", session.Agents[0].AgentName);
        Assert.Equal("/root/waiting", session.Agents[0].AgentPath);
        Assert.Equal("implementer", session.Agents[0].Role);
        Assert.Equal(first.Select(item => item.Id), second.Select(item => item.Id));
        Assert.Equal(session.Agents.Select(item => item.Id), second.Single(item => item.Id == session.Id).Agents.Select(item => item.Id));
    }

    [Fact]
    public void MetadataRefreshCannotPreventExpiryAndNewWorkReintroducesSession()
    {
        var root = Record("root", null, -20, -6) with { UpdatedAt = Now };
        Assert.Empty(Project([root]));
        Assert.Empty(Project([root with { Turn = root.Turn! with { EndedAt = Now.AddMinutes(-5) } }]));
        var logs = new CodexRolloutBatch(new()
        {
            ["root"] = new(root.Turn, Now, null, null, null, null, null, null, null, null, [], true, Now,
                Now.AddSeconds(-20))
        }, true);
        var session = Assert.Single(Project([root], logs: logs));
        Assert.False(session.Active);
        Assert.Equal(Now.AddSeconds(-20), session.Row.TimeAt);
        Assert.Single(Project([root with { Turn = new("new", "inProgress", Now, null, null) }],
            new(new() { ["root"] = new("active", []) }, true)));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("waitingOnApproval")]
    [InlineData("waitingOnUserInput")]
    public void ActiveChildRetainsOldParentAndRemainsVisibleAcrossRunBoundaries(string activity)
    {
        var root = Record("root", null, -20, -10);
        var child = Record("child", "root", -40, null);
        var runtime = new CodexDaemonBatch(new()
        {
            ["child"] = new("active", activity == "running" ? [] : [activity])
        }, true);
        var session = Assert.Single(Project([root, child], runtime));
        Assert.True(session.Active);
        Assert.Equal(Id("child"), Assert.Single(session.Agents).Id);
        Assert.Equal(activity, session.Agents[0].Status);
    }

    [Fact]
    public void DerivesRunStartFromDurationAndHandlesUnknownBoundaryConservatively()
    {
        var root = Record("root", null, -10, -1);
        var child = Record("child", "root", -5, -2);
        var derived = root with { Turn = root.Turn! with { StartedAt = null, DurationMs = 9 * 60_000 } };
        Assert.Single(Assert.Single(Project([derived, child])).Agents);
        var unknown = root with { Turn = root.Turn! with { StartedAt = null, DurationMs = null } };
        Assert.Empty(Assert.Single(Project([unknown, child])).Agents);
    }

    [Fact]
    public void AgentClockUsesCompletionAndActiveRootCannotReuseAPreviousCompletedTurnClock()
    {
        var root = Record("root", null, -10, -1);
        var child = Record("child", "root", -5, -2);
        var logs = new CodexRolloutBatch(new()
        {
            ["child"] = new(child.Turn, null, null, null, null, null, null, null, null, null, [], true, Now,
                Now.AddSeconds(-20))
        }, true);
        var session = Assert.Single(Project([root, child], logs: logs));
        Assert.Equal(Now.AddMinutes(-2), Assert.Single(session.Agents).TimeAt);
        Assert.Equal(Now.AddSeconds(-20), session.Row.TimeAt);
        var active = Assert.Single(Project([root], new(new() { ["root"] = new("active", []) }, true)));
        Assert.Null(active.Row.TimeAt);
    }

    [Fact]
    public void CompletedNestedAgentFromAnOlderBranchDoesNotJoinTheLatestRootRun()
    {
        var root = Record("root", null, -10, -1);
        var prior = Record("prior", "root", -20, null);
        var nested = Record("nested", "prior", -5, -2);
        var current = Record("current", "root", -8, -3);
        var currentNested = Record("current-nested", "current", -6, -4);
        var runtime = new CodexDaemonBatch(new() { ["prior"] = new("active", []) }, true);
        var session = Assert.Single(Project([root, prior, nested, current, currentNested], runtime));
        Assert.Contains(session.Agents, row => row.Id == Id("prior"));
        Assert.Contains(session.Agents, row => row.Id == Id("current-nested"));
        Assert.DoesNotContain(session.Agents, row => row.Id == Id("nested"));
    }

    private static CodexCompactSession[] Project(CodexThreadRecord[] rows, CodexDaemonBatch? runtime = null,
        CodexRolloutBatch? logs = null)
    {
        var sessions = new List<CodexCompactSession>();
        CodexMonitorProjection.Build(rows, runtime ?? new([], true), Now, true, logs ?? new([], true), Now,
            true, true, false, null, null, Now, 24, compactSessions: sessions);
        return sessions.ToArray();
    }

    private static string Id(string value) => CodexMonitorProjection.PublicId(value);

    private static CodexThreadRecord Record(string id, string? parent, int started, int? ended) =>
        new(id, parent, parent is null ? "root" : "subagent", null, null, "HomeOps", "/root/" + id,
            "Zeno", "implementer", "gpt-6.2-sol", "medium", Now.AddMinutes(started), Now, null,
            new(id + "-turn", ended.HasValue ? "completed" : "inProgress", Now.AddMinutes(started),
                ended.HasValue ? Now.AddMinutes(ended.Value) : null, null));
}
