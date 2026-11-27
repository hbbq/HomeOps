using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AgentControllerHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-26T18:00:00Z");
    private const string Repo = "hbbq/HomeOps";
    private readonly string folder = Path.Combine(Path.GetTempPath(), "HomeOps-AgentHistory-" + Guid.NewGuid().ToString("N"));

    public AgentControllerHistoryTests() => Directory.CreateDirectory(folder);

    [Fact]
    public async Task PartialTailWaitsForNewlineAndSurvivesRestart()
    {
        var id = Guid.NewGuid();
        var log = Path.Combine(folder, "controller-runs.jsonl");
        var checkpoint = Path.Combine(folder, "cursor.json");
        var terminal = Summary(id, "implement", Now.AddHours(-1), "success", Item(3));
        await File.WriteAllTextAsync(log, Started(id, "implement", Now.AddHours(-2)) + "\n" + terminal + "\r");
        var source = Source(log, checkpoint);
        var before = await source.ReadAsync(CancellationToken.None);
        var incomplete = Assert.IsType<AgentHistoryData>(before.Data);
        Assert.Equal(1, incomplete.UnresolvedCount);
        Assert.Equal(0, incomplete.Today.Implementations);
        Assert.Empty(incomplete.Active);
        Assert.False(incomplete.IdleConfirmed);
        Assert.Null(incomplete.WorkObservedAt);

        await File.AppendAllTextAsync(log, "\n" + terminal + "\n");
        var after = await Source(log, checkpoint).ReadAsync(CancellationToken.None);
        var complete = Assert.IsType<AgentHistoryData>(after.Data);
        Assert.Equal(0, complete.UnresolvedCount);
        Assert.Equal(1, complete.Today.Runs);
        Assert.Equal(1, complete.Today.Steps);
        Assert.Equal(1, complete.Today.Implementations);
        Assert.Equal(0, complete.Today.Failures);
        Assert.Contains(after.Events!, entry => entry.Type == "implementation_delivered" &&
            entry.SourceTime == Now.AddHours(-1));
        Assert.Single(after.Events!, entry => entry.Type == "implementation_delivered");
    }

    [Fact]
    public async Task RotationDrainsUnreadArchiveAndDoesNotDoubleCountCopiedLines()
    {
        var earlier = Guid.NewGuid();
        var rotated = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        var historical = Summary(earlier, "triage", Now.AddHours(-9), "success", Item(1));
        var archivedTail = Summary(rotated, "investigate", Now.AddHours(-8), "success", Item(2));
        var latest = Summary(fresh, "implement", Now.AddHours(-4), "success", Item(3));
        var log = Path.Combine(folder, "controller-runs.jsonl");
        var checkpoint = Path.Combine(folder, "cursor.json");
        await File.WriteAllTextAsync(log, historical + "\n");
        await Source(log, checkpoint).ReadAsync(CancellationToken.None);

        await File.AppendAllTextAsync(log, archivedTail + "\n");
        File.Move(log, log + ".1");
        await File.WriteAllTextAsync(log, historical + "\n" + latest + "\n");

        var after = await Source(log, checkpoint).ReadAsync(CancellationToken.None);
        var projection = Assert.IsType<AgentHistoryData>(after.Data);
        Assert.Equal(3, projection.Today.Runs);
        Assert.Equal(3, projection.Today.Steps);
        Assert.Equal(1, projection.Today.Implementations);
        Assert.Contains(after.Events!, entry => entry.Type == "investigate_completed");
    }

    [Fact]
    public async Task TruncationAndRegrowthPastPriorOffsetRestartsAtFileBeginning()
    {
        var log = Path.Combine(folder, "controller-runs.jsonl");
        var checkpoint = Path.Combine(folder, "cursor.json");
        var old = Summary(Guid.NewGuid(), "triage", Now.AddDays(-9), "success", Item(11));
        var one = Summary(Guid.NewGuid(), "triage", Now.AddHours(-1), "success", Item(1));
        var two = Summary(Guid.NewGuid(), "triage", Now.AddMinutes(-15), "success", Item(2));
        await File.WriteAllTextAsync(log, old + "\n");
        await Source(log, checkpoint).ReadAsync(CancellationToken.None);
        await File.WriteAllTextAsync(log, one + "\n" + two + "\n");

        var after = await Source(log, checkpoint).ReadAsync(CancellationToken.None);
        var projection = Assert.IsType<AgentHistoryData>(after.Data);
        Assert.Equal(2, projection.Today.Runs);
        Assert.Equal(2, projection.Today.Steps);
        Assert.False(projection.HasCompleteSevenDays);
        Assert.Equal(Now.AddHours(-1), projection.CoverageSince);
    }

    [Fact]
    public async Task CountsCompletedRunsStepsAndUniqueDeliveriesIndependently()
    {
        var log = Path.Combine(folder, "controller-runs.jsonl");
        var checkpoint = Path.Combine(folder, "cursor.json");
        var ideate = Guid.NewGuid();
        var failed = Guid.NewGuid();
        var lines = new[]
        {
            Summary(Guid.NewGuid(), "reject", Now.AddDays(-8), "skipped"),
            Summary(Guid.NewGuid(), "implement", Now.AddDays(-2), "success", Item(50)),
            Summary(Guid.NewGuid(), "implement", Now.AddHours(-5), "success", Item(50), Item(50), Item(60)),
            Summary(Guid.NewGuid(), "review", Now.AddHours(-4), "success", Item(69, "pull request"), Item(70, "pull request")),
            Repository(ideate, Now.AddHours(-3), Repo, "proposed_idea"),
            Repository(ideate, Now.AddHours(-3), Repo, "proposed_idea"),
            Repository(ideate, Now.AddHours(-3), "hbbq/Resident", "no_idea"),
            Summary(ideate, "ideate", Now.AddHours(-2), "success"),
            Summary(failed, "implement", Now.AddMinutes(-15), "error",
                "ImplementationError: Implementation failed while running configured verification: Private output", Item(71)),
            Summary(failed, "implement", Now.AddMinutes(-15), "error",
                "ImplementationError: Implementation failed while running configured verification: Duplicated output", Item(71)),
            Summary(Guid.NewGuid(), "implement", Now.AddMinutes(-10), "error",
                "ImplementationError: Implementation failed while running configured verification: Private output", Item(72)),
        };
        await File.WriteAllTextAsync(log, string.Join('\n', lines) + "\n", new UTF8Encoding(false));

        var result = await Source(log, checkpoint).ReadAsync(CancellationToken.None);
        var data = Assert.IsType<AgentHistoryData>(result.Data);
        Assert.Equal(new AgentHistoryTotals(5, 3, 1, 2), data.Today);
        Assert.Equal(new AgentHistoryTotals(6, 4, 2, 2), data.LastSevenDays);
        Assert.True(data.HasCompleteSevenDays);
        Assert.Single(data.Projects);
        Assert.Equal(new AgentHistoryProject("HomeOps", 4, 2, 2), data.Projects[0]);
        Assert.Equal("verification_failed", Assert.Single(data.Recurring).Problem);
        Assert.Single(result.Events!, entry => entry.Type == "verification_failed");
        Assert.Equal(2, result.Events!.Count(entry => entry.Type == "implementation_delivered"));
        Assert.DoesNotContain(result.Events!, entry => entry.Text.Contains("Private", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyRecentUnambiguousOpenRunWithMatchingProcessIsLive()
    {
        var current = new AgentHistoryRun(Guid.NewGuid(), "implement", Now.AddMinutes(-3),
            StartedAt: Now.AddMinutes(-3), TimeoutSeconds: 300);
        var candidate = current.StartedAt!.Value.AddSeconds(-1);
        var old = current with { Id = Guid.NewGuid(), StartedAt = Now.AddHours(-8) };
        var closed = current with
        {
            Summary = new AgentHistorySummary(Now.AddMinutes(-1), Now, "success", [], [], false)
        };
        var ambiguous = current with { Id = Guid.NewGuid(), Stage = "review", StartedAt = candidate.AddSeconds(5) };

        Assert.Equal(current, Assert.Single(AgentHistoryProjection.MatchActive([current, old], [candidate], Now)));
        Assert.Empty(AgentHistoryProjection.MatchActive([old], [old.StartedAt!.Value], Now));
        Assert.Empty(AgentHistoryProjection.MatchActive([closed], [candidate], Now));
        Assert.Empty(AgentHistoryProjection.MatchActive([current, ambiguous], [candidate], Now));
        Assert.Empty(AgentHistoryProjection.MatchActive([current], [], Now));

        var second = current with { Id = Guid.NewGuid(), StartedAt = Now.AddMinutes(-1) };
        Assert.Equal(new[] { current, second }, AgentHistoryProjection.MatchActive(
            [current, second], [candidate, second.StartedAt!.Value], Now));
    }

    [Fact]
    public void DashboardSeparatesPendingDecisionsAndKeepsSubjectsInternal()
    {
        using var snapshot = JsonDocument.Parse("""
            {
              "schema_version": 1,
              "refreshed_at": "2026-11-26T17:55:00Z",
              "repositories": {
                "hbbq/HomeOps": {
                  "items": [
                    {"kind":"issue","number":1,"state":"queued_triage"},
                    {"kind":"issue","number":2,"state":"awaiting_investigation_decision"},
                    {"kind":"issue","number":3,"state":"awaiting_implementation_decision"},
                    {"kind":"issue","number":4,"state":"queued_implementation"},
                    {"kind":"issue","number":5,"state":"future_state"}
                  ]
                }
              }
            }
            """);
        var reading = AgentControllerOperationsSource.Project(snapshot.RootElement, Now);
        var data = Assert.IsType<AgentControllerData>(reading.Data);
        Assert.Equal(1, data.Ideas);
        Assert.Equal(1, data.Stages["awaiting_investigation_decision"]);
        Assert.Equal(1, data.Stages["awaiting_implementation_decision"]);
        Assert.Equal(1, data.Stages["unknown"]);
        Assert.Equal(2, data.DecisionItems.Count);
        Assert.DoesNotContain(nameof(data.DecisionItems), JsonSerializer.Serialize(data));
    }

    [Fact]
    public void ConfirmedLiveStartSharesHistoricalEventIdentityAndSourceTime()
    {
        var id = Guid.NewGuid();
        var started = Now.AddMinutes(-3);
        var observed = started.AddSeconds(17);
        var state = new AgentHistoryCheckpoint();
        var run = new AgentHistoryRun(id, "implement", started, started, observed, 600);
        state.Runs[id] = run;
        Assert.Empty(AgentHistoryProjection.Build(state, [], Now).Events);
        var live = AgentHistoryProjection.Build(state, [new AgentHistoryActive("implement", "HomeOps", started, id)], Now);
        var initial = Assert.Single(live.Events);
        Assert.Equal(started, initial.SourceTime);
        Assert.Equal(observed, initial.ObservedAt);

        state.Runs[id] = run with
        {
            Summary = new AgentHistorySummary(Now, Now, "success", [new(Repo, "issue", 5)], [Repo], false)
        };
        var later = AgentHistoryProjection.Build(state, [], Now);
        var retained = Assert.Single(later.Events, item => item.Type == "implement_started");
        Assert.Equal(initial.Id, retained.Id);
        Assert.Equal(initial.SourceTime, retained.SourceTime);
        Assert.Equal(initial.ObservedAt, retained.ObservedAt);
    }

    private AgentControllerHistorySource Source(string log, string checkpoint) =>
        new(Options.Create(new OperationsOptions
        {
            AgentHistory = new() { Path = log, CheckpointPath = checkpoint, RunnerStatePath = "" }
        }), new TestHost(folder), new FixedTime());

    private static string Started(Guid id, string stage, DateTimeOffset at) =>
        JsonSerializer.Serialize(new { timestamp = at, @event = "started", run_id = id, stage, timeout_seconds = 600 });

    private static string Summary(Guid id, string stage, DateTimeOffset at, string result, params object[] items) =>
        Summary(id, stage, at, result, null, items);

    private static string Summary(Guid id, string stage, DateTimeOffset at, string result, string? error, params object[] items) =>
        JsonSerializer.Serialize(new
        {
            timestamp = at, @event = "summary", run_id = id, stage, result, error_summary = error,
            items, repositories = new[] { Repo }
        });

    private static object Item(int number, string kind = "issue") => new { repository = Repo, kind, number };

    private static string Repository(Guid id, DateTimeOffset at, string repository, string outcome) =>
        JsonSerializer.Serialize(new { timestamp = at, @event = "repository_completed", run_id = id,
            stage = "ideate", repository, result = "success", outcome });

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            File.Delete(file);
        }
        Directory.Delete(folder);
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestHost(string path) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "HomeOps.Api.Tests";
        public string ContentRootPath { get; set; } = path;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
