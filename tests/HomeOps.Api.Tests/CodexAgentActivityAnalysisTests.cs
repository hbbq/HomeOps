using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexAgentActivityAnalysisTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly CodexAnalyticsRange Range = new(Start, Start.AddMinutes(10));
    private static readonly CodexActivityThread Root = new("root", null, "root", "root", "ProjectActuate", null, Start);
    private static readonly CodexActivityThread Child = new("child", "root", "root", "subagent", "ProjectActuate", "reviewer", Start.AddSeconds(12));
    private static readonly CodexActivityThread Nested = new("nested", "child", "root", "subagent", "ProjectActuate", "tester", Start.AddSeconds(23));

    [Fact]
    public void ClosesOnlyPairedBoundariesAndSeparatesTurnWaitAndActualModelTime()
    {
        var data = Read(events:
        [
            E("root", "turnStart", -20, "turn-1", "turn-1"),
            E("root", "turnContext", 1, "ctx", "turn-1", model: "parent", effort: "high"),
            E("root", "agentWaitStart", 17, "wait-1", "turn-1"),
            E("root", "agentWaitEnd", 40, "wait-1", "turn-1"),
            E("root", "approvalWaitStart", 42, "permit", "turn-1"),
            E("root", "approvalWaitEnd", 44, "permit", "turn-1"),
            E("root", "turnEnd", 90, "turn-1", "turn-1", evidence: "aborted"),
            E("root", "turnStart", 100, "turn-2", "turn-2"),
            E("root", "inputWaitStart", 123, "input", "turn-2"),
            E("root", "approvalWaitEnd", 132, "orphan", "turn-2")
        ]);
        var output = CodexAgentActivityModel.Build(data, Range, new Dictionary<string, string>());
        var turn = Assert.Single(output.Reconstructed.Where(span => span.Kind == "turn"));
        Assert.Equal(Start, turn.From);
        Assert.Equal(Start.AddSeconds(90), turn.To);
        Assert.Equal("parent", turn.Model);
        Assert.Equal("aborted", turn.Outcome);
        Assert.Equal(23, CodexAgentActivityModel.Seconds(output.Reconstructed, "agentWait"));
        Assert.Equal(2, CodexAgentActivityModel.Seconds(output.Reconstructed, "approvalWait"));
        Assert.DoesNotContain(output.Reconstructed, span => span.Kind is "inputWait" or "model");
        Assert.Equal(3, output.UnknownBoundaries);
    }

    [Fact]
    public void MonitorGapsAndProcessChangesDoNotCarryAFormerActiveState()
    {
        var data = Read(observations:
        [
            O("one", 0, "complete", new CodexAnalyticsObservedState("root", "active", "waitingOnUserInput")),
            O("one", 30, "complete"),
            O("one", 130, "complete"),
            O("two", 140, "complete", new CodexAnalyticsObservedState("root", "active", "waitingOnApproval")),
            O("two", 165, "complete"),
            O("two", 184, "unknown")
        ]);
        var output = CodexAgentActivityModel.Build(data, Range, new Dictionary<string, string>());
        Assert.Empty(output.Reconstructed);
        Assert.Equal(55, CodexAgentActivityModel.Seconds(output.Observed, "turn"));
        Assert.Equal(30, CodexAgentActivityModel.Seconds(output.Observed, "inputWait"));
        Assert.Equal(25, CodexAgentActivityModel.Seconds(output.Observed, "approvalWait"));
        Assert.Contains(output.Observed, span => span.Evidence == "observedBetweenSamples");
        Assert.Equal(2, output.ObservationGaps);
    }

    [Fact]
    public void DelegationsKeepActualAndRequestedSettingsSeparateAndOnlyBillTheSpawnOnce()
    {
        var data = Read(events:
        [
            E("root", "spawnRequest", 10, "s1", model: "root-model", effort: "ultra", target: "review", requested: "requested"),
            E("root", "spawnResult", 11, "s1", target: "review"),
            E("root", "spawnResult", 13, "s1", related: "child", model: "review-hint", effort: "high", target: "/root/review"),
            E("child", "modelResponse", 14, "child-first", "review-turn", model: "review-actual", effort: "medium"),
            E("child", "spawnRequest", 20, "s2", model: "review-actual", effort: "medium", target: "nested"),
            E("child", "spawnResult", 24, "s2", related: "nested", model: "test-actual", effort: "low"),
            E("nested", "modelResponse", 29, "nested-first", "test-turn", model: "test-actual", effort: "low"),
            E("root", "followupRequest", 50, "f1", target: "review", model: "root-model", effort: "high"),
            E("root", "followupResult", 51, "f1", related: "child", model: "second-actual", effort: "high"),
            E("child", "modelResponse", 53, "child-second", "second-turn", model: "second-actual", effort: "high"),
            E("root", "spawnRequest", 60, "unconfirmed", target: "never")
        ]);
        var resolved = CodexAgentDelegations.Resolve(data, Range, new Dictionary<string, string>());
        Assert.Equal(3, resolved.Length);
        Assert.Collection(resolved,
            row =>
            {
                Assert.True(row.Spawn);
                Assert.Equal("requested", row.RequestedModel);
                Assert.Equal("review-actual", row.ChildModel);
                Assert.Equal("ultra", row.ParentEffort);
            },
            row =>
            {
                Assert.Equal("child", row.ParentId);
                Assert.Equal("nested", row.ChildId);
                Assert.Equal("tester", row.Role);
            },
            row =>
            {
                Assert.False(row.Spawn);
                Assert.Equal("child", row.ChildId);
                Assert.Equal("second-actual", row.ChildModel);
            });
        var matrix = CodexAgentDelegations.Matrix(resolved, new Dictionary<string, CodexAnalyticsTotals>
        {
            ["child"] = new(10, 4, 7, 2, 1, 0.1m, 1, 0),
            ["nested"] = new(20, 6, 9, 3, 1, 0.3m, 1, 0)
        });
        Assert.Equal(46, matrix.Sum(row => row.Totals?.Total ?? 0));
        Assert.Null(Assert.Single(matrix.Where(row => row.Followups == 1)).Totals);
    }

    [Fact]
    public void OwnerlessPaginatedTurnMustMatchAVerifiedReplyOnThatSameThread()
    {
        var known = E("child", "turnStart", 10, "child-own", "child-own");
        var knownEnd = E("child", "turnEnd", 30, "child-own", "child-own");
        var inherited = E("child", "turnStart", 15, "other", "other");
        var inheritedEnd = E("child", "turnEnd", 25, "other", "other");
        var data = Read(events:
        [
            known with { Event = known.Event with { NeedsOwnedTurn = true } },
            knownEnd with { Event = knownEnd.Event with { NeedsOwnedTurn = true } },
            inherited with { Event = inherited.Event with { NeedsOwnedTurn = true } },
            inheritedEnd with { Event = inheritedEnd.Event with { NeedsOwnedTurn = true } },
            E("child", "modelResponse", 20, "reply", "child-own", model: "child-model"),
            E("root", "modelResponse", 23, "other-reply", "other", model: "parent-model")
        ]);
        var output = CodexAgentActivityModel.Build(data, Range, new Dictionary<string, string>());
        var span = Assert.Single(output.Reconstructed);
        Assert.Equal("child-own", span.TurnId);
        Assert.Equal("child-model", span.Model);
        Assert.Equal(2, output.UnknownBoundaries);
    }

    private static CodexActivityRead Read(CodexActivityEvent[]? events = null, CodexActivityObservation[]? observations = null) =>
        new([Root, Child, Nested], events ?? [], observations ?? [], new("complete", [], 0, 0, false));

    private static CodexActivityEvent E(string thread, string kind, int seconds, string key, string? turn = null,
        string? related = null, string? model = null, string? effort = null, string? target = null,
        string? requested = null, string? evidence = null) =>
        new(thread, new(kind, Start.AddSeconds(seconds), key, turn, related, model, effort, RequestedModel: requested,
            Evidence: evidence, Target: target));

    private static CodexActivityObservation O(string generation, int seconds, string coverage, params CodexAnalyticsObservedState[] states) =>
        new(generation, Start.AddSeconds(seconds), coverage, "monitorAppServer", states);
}
