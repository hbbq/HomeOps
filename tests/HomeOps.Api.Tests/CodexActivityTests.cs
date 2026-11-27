using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexActivityTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-26T19:00:00Z");
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "homeops-codex-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task KeepsIncompleteBytesOutAndCountsDuplicateTotalsOnlyOnce()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "rollout-parent.jsonl");
        var project = Path.Combine(_temp, "BQ", "HomeOps");
        var mapping = Mapping();
        var first = Session(Guid.NewGuid(), project, Now.AddMinutes(-30)) + "\n" +
            Context(project) + "\n" + Usage(Now.AddMinutes(-20), Tokens(100, 20, 40, 8), Tokens(100, 20, 40, 8)) + "\n";
        var next = Usage(Now.AddMinutes(-10), Tokens(160, 40, 55, 14), Tokens(60, 20, 15, 6));
        await File.WriteAllTextAsync(file, first + next[..20]);
        var before = await Read(file, null, mapping);
        Assert.Equal(first.Length, before.Offset);

        // Simulate saving and restoring the committed parser state.
        var restored = JsonSerializer.Deserialize<CodexActivityRolloutState>(JsonSerializer.Serialize(before));
        await File.AppendAllTextAsync(file, next[20..] + "\n" + next + "\n");
        var after = await Read(file, restored, mapping);
        var data = CodexActivityProjection.Build([after, after], Now, true, null);

        Assert.Equal(200, data.TodayTokens);
        Assert.Equal(1, data.TodaySessions);
        Assert.Equal("HomeOps", Assert.Single(data.Projects).Name);
        Assert.Equal(new CodexActivityTokenTotals(160, 40, 55, 14), data.TodayBreakdown);
        Assert.Null(data.ActiveSessions);
    }

    [Fact]
    public async Task ReplacementsResetCursorAndDoNotRetainPreviousContribution()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "rollout-rotate.jsonl");
        var project = Path.Combine(_temp, "BQ", "HomeOps");
        var original = Session(Guid.NewGuid(), project, Now.AddMinutes(-30)) + "\n" +
            Context(project) + "\n" + Usage(Now.AddMinutes(-20), Tokens(600, 400), Tokens(600, 400)) + "\n";
        await File.WriteAllTextAsync(file, original);
        var old = await Read(file, null, Mapping());

        var newSession = Session(Guid.NewGuid(), project, Now.AddMinutes(-30)) + "\n" +
            Context(project) + "\n" + Usage(Now.AddMinutes(-15), Tokens(8, 4), Tokens(8, 4)) + "\n";
        await File.WriteAllTextAsync(file, newSession);
        var current = await Read(file, old, Mapping());

        Assert.NotEqual(old.SessionHash, current.SessionHash);
        Assert.Equal(12, CodexActivityProjection.Build([current], Now, true, null).TodayTokens);
    }

    [Fact]
    public async Task ChildPrefixAndAmbiguousForkDoNotDoubleCountParent()
    {
        Directory.CreateDirectory(_temp);
        var project = Path.Combine(_temp, "BQ", "HomeOps");
        var parentId = Guid.NewGuid();
        var parent = Session(parentId, project, Now.AddMinutes(-30)) + "\n" +
            Context(project) + "\n" + Usage(Now.AddMinutes(-20), Tokens(100, 20), Tokens(100, 20)) + "\n";
        var own = Context(project) + "\n" + Usage(Now.AddMinutes(-5), Tokens(10, 5), Tokens(10, 5)) + "\n";
        var childLine = Session(Guid.NewGuid(), project, Now.AddMinutes(-15), parentId, 3);
        var forkLine = Session(Guid.NewGuid(), project, Now.AddMinutes(-15), parentId, null);
        var parentFile = Path.Combine(_temp, "rollout-parent.jsonl");
        var childFile = Path.Combine(_temp, "rollout-child.jsonl");
        var forkFile = Path.Combine(_temp, "rollout-fork.jsonl");
        await File.WriteAllTextAsync(parentFile, parent);
        await File.WriteAllTextAsync(childFile, childLine + "\n" + parent + own);
        await File.WriteAllTextAsync(forkFile, forkLine + "\n" + parent + own);

        var states = await Task.WhenAll(new[] { parentFile, childFile, forkFile }.Select(file => Read(file, null, Mapping())));
        var projected = CodexActivityProjection.Build(states, Now, true, null);

        Assert.Equal(135, projected.TodayTokens);
        Assert.Equal(3, projected.TodaySessions);
        Assert.Equal(15, projected.Origins.Single(row => row.Name == "Subagent").Tokens);
    }

    [Fact]
    public async Task HandlesCrossRepoAndLocalMidnightWithoutProjectPathOrRawEventText()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "rollout-midnight.jsonl");
        var project = Path.Combine(_temp, "BQ", "HomeOps");
        var worktree = Path.Combine(_temp, "AgentWork", "AgentController-42", "src");
        var late = DateTimeOffset.Parse("2026-11-25T23:05:00Z");
        var early = late.AddMinutes(-10);
        var rows = Session(Guid.NewGuid(), project, early.AddMinutes(-1)) + "\n" +
            Context(project, model: "not-a-verified-api-key") + "\n" + Usage(early, Tokens(100, 15), Tokens(100, 15)) + "\n" +
            Context(worktree) + "\n" + Usage(late, Tokens(150, 20), Tokens(50, 5)) + "\n";
        await File.WriteAllTextAsync(file, rows);
        var state = await Read(file, null, Mapping());
        var data = CodexActivityProjection.Build([state], Now, true, null);

        Assert.Equal(55, data.TodayTokens);
        Assert.Equal(170, data.SevenDayTokens);
        Assert.Equal(55, data.Hours.Single(x => x.Hour == 0).Tokens);
        Assert.Equal("Flera BQ-projekt", Assert.Single(data.Projects).Name);
        Assert.Equal(1, data.SevenDaySessions);
        Assert.DoesNotContain(_temp, JsonSerializer.Serialize(state));
        Assert.DoesNotContain("not-a-verified-api-key", JsonSerializer.Serialize(data));
    }

    [Fact]
    public void MapsWorkspaceRootRepoAndWorktreeWithoutGuessingExternalNames()
    {
        var projects = Mapping();
        Assert.Equal("BQ (roten)", projects.Location(Path.Combine(_temp, "BQ")));
        Assert.Equal("HomeOps", projects.Location(Path.Combine(_temp, "BQ", "HomeOps", "src")));
        Assert.Equal("AgentController", projects.Location(Path.Combine(_temp, "AgentWork", "AgentController-42", "src")));
        Assert.Equal("Utanför BQ", projects.Location(Path.Combine(_temp, "BQ-Other", "HomeOps")));
        Assert.Equal("Utanför BQ", projects.Location(Path.Combine(_temp, "AgentWork", "Test-42")));
        Assert.Equal("Okänt projekt", projects.Location("relative"));
    }

    [Fact]
    public void KeepsOfficialAccountBucketsSeparateAndDoesNotPublishRawThreadUsage()
    {
        using var json = JsonDocument.Parse("""
            {
                "summary":{"lifetimeTokens":800,"peakDailyTokens":null},
                "dailyUsageBuckets":[{"startDate":"2026-11-26","tokens":30}],
                "threadUsage":{"data":[{"secret":"must stay internal"}]}
            }
            """);
        var account = CodexActivityProjection.ReadAccount(json.RootElement, Now);
        var data = CodexActivityProjection.Build([], Now, true, account);

        Assert.Equal(0, data.TodayTokens);
        Assert.Equal(800, data.Account!.LifetimeTokens);
        Assert.Equal(30, Assert.Single(data.Account.Days!).Tokens);
        Assert.DoesNotContain("must stay internal", JsonSerializer.Serialize(data));
    }

    private CodexActivityProjects Mapping() =>
        new(Path.Combine(_temp, "BQ"), Path.Combine(_temp, "AgentWork"), ["HomeOps", "AgentController"]);

    private static async Task<CodexActivityRolloutState> Read(string file, CodexActivityRolloutState? previous, CodexActivityProjects mapper)
    {
        var result = await CodexActivityRollout.AdvanceAsync(file, File.GetLastWriteTimeUtc(file), previous, mapper, Now,
            1024 * 1024, CancellationToken.None);
        Assert.False(result.BudgetExhausted);
        return result.State;
    }

    private static string Session(Guid id, string cwd, DateTimeOffset created, Guid? parent = null, long? ordinal = null)
    {
        var source = parent is null ? (object)"vscode" : new { subagent = new { thread_spawn = new { parent_thread_id = parent } } };
        return JsonSerializer.Serialize(new
        {
            type = "session_meta",
            payload = new { id, timestamp = created, cwd, source,
                thread_source = parent is null ? "user" : "subagent", parent_thread_id = parent,
                subagent_history_start_ordinal = ordinal, instructions = "must stay internal" }
        });
    }

    private static string Context(string cwd, string model = "gpt-6.2-astra") =>
        JsonSerializer.Serialize(new { type = "turn_context", payload = new { cwd, model, effort = "high" } });

    private static object Tokens(long input, long output, long cached = 0, long reasoning = 0) =>
        new { input_tokens = input, output_tokens = output, cached_input_tokens = cached, reasoning_output_tokens = reasoning, total_tokens = input + output };

    private static string Usage(DateTimeOffset time, object cumulative, object last) =>
        JsonSerializer.Serialize(new { timestamp = time, type = "event_msg", payload = new
        {
            type = "token_count",
            info = new { total_token_usage = cumulative, last_token_usage = last }
        } });

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }
}