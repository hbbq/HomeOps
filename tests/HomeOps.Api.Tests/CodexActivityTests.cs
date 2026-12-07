using System.Text.Json;
using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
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
        Assert.Equal(1, projected.TodayMainSessions);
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
    public async Task FourteenDayHistoryStartsAtStockholmMidnightAndKeepsTheLegacyWeek()
    {
        Directory.CreateDirectory(_temp);
        var file = Path.Combine(_temp, "rollout-history.jsonl");
        var project = Path.Combine(_temp, "BQ", "HomeOps");
        var now = DateTimeOffset.Parse("2026-03-29T22:30:00Z"); // 00:30 on March 30 after the DST change.
        var start = DateTimeOffset.Parse("2026-03-16T23:00:00Z"); // 00:00 on March 17 before the DST change.
        var rows = new[]
        {
            Session(Guid.NewGuid(), project, start.AddMinutes(-2)),
            Usage(start.AddTicks(-1), Tokens(100, 0), Tokens(100, 0)),
            Usage(start, Tokens(200, 0), Tokens(100, 0)),
            Usage(now, Tokens(300, 0), Tokens(100, 0))
        };
        await File.WriteAllTextAsync(file, string.Join('\n', rows) + "\n");
        var scan = await CodexActivityRollout.AdvanceAsync(file, now, null, Mapping(), now, 1024 * 1024, default);
        var data = CodexActivityProjection.Build([scan.State, scan.State], now, true, null);

        Assert.True(data.FourteenDayHistoryComplete);
        Assert.Equal(14, data.FourteenDayHistory.Length);
        Assert.Equal(new DateOnly(2026, 3, 17), data.FourteenDayHistory[0].Date);
        Assert.Equal(new DateOnly(2026, 3, 30), data.FourteenDayHistory[^1].Date);
        Assert.Equal(100, data.FourteenDayHistory[0].Tokens);
        Assert.Equal(0, data.FourteenDayHistory[1].Tokens);
        Assert.Equal(200, data.FourteenDayHistory.Sum(day => day.Tokens));
        Assert.Equal(100, data.TodayTokens);
        Assert.Equal(100, data.SevenDayTokens);
        Assert.Equal(7, data.Days.Length);
        Assert.DoesNotContain("FourteenDayHistory", JsonSerializer.Serialize(data));

        var incomplete = CodexActivityProjection.Build([scan.State], now, true, null, historyComplete: false);
        Assert.False(incomplete.FourteenDayHistoryComplete);
        Assert.Empty(incomplete.FourteenDayHistory);
        Assert.True(incomplete.IsComplete);
        Assert.Equal(100, incomplete.SevenDayTokens);
    }

    [Fact]
    public async Task RebuildsTheOldCheckpointWithPreviouslyPrunedDays()
    {
        Directory.CreateDirectory(_temp);
        var root = Path.Combine(_temp, "sessions");
        var workspace = Path.Combine(_temp, "BQ");
        var worktrees = Path.Combine(_temp, "AgentWork");
        var checkpointPath = Path.Combine(_temp, "codex-activity-v1.json");
        var project = Path.Combine(workspace, "HomeOps");
        var start = Now.AddDays(-12);
        const string filename = "rollout-history.jsonl";
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, filename);
        await File.WriteAllTextAsync(file, string.Join('\n', Session(Guid.NewGuid(), project, start.AddMinutes(-1)),
            Usage(start, Tokens(100, 0), Tokens(100, 0)), Usage(Now, Tokens(200, 0), Tokens(100, 0))) + "\n");
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime);
        var previous = await Read(file, null, Mapping());
        previous.Buckets.RemoveAll(bucket => bucket.Date < CodexActivityProjection.LocalDate(Now.AddDays(-9)));
        var old = new CodexActivityCheckpoint(CodexActivitySource.Digest(string.Join('\n', root, workspace, worktrees)),
            new() { [CodexActivitySource.Digest(filename)] = previous });
        await File.WriteAllTextAsync(checkpointPath, JsonSerializer.Serialize(old));

        var settings = Options.Create(new OperationsOptions
        {
            CodexActivity = new CodexActivityOptions
            {
                SessionsPath = root, WorkspacePath = workspace, WorktreesPath = worktrees,
                CheckpointPath = checkpointPath, IncludeAccountUsage = false
            }
        });
        var source = new CodexActivitySource(settings, new TestEnvironment(_temp), new FixedClock(), new NoAppServer());
        var reading = await source.ReadAsync(default);
        var data = Assert.IsType<CodexActivityData>(reading.Data);
        Assert.True(data.FourteenDayHistoryComplete);
        Assert.Equal(100, data.FourteenDayHistory.Single(day => day.Date == CodexActivityProjection.LocalDate(start)).Tokens);
        Assert.Equal(100, data.TodayTokens);
        var migrated = JsonSerializer.Deserialize<CodexActivityCheckpoint>(await File.ReadAllTextAsync(checkpointPath));
        Assert.NotEqual(old.Configuration, migrated!.Configuration);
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

    [Fact]
    public async Task ShadowPublishesLegacyAndWritesOnePrivateComparisonUsingTheSameCutoff()
    {
        var root = Path.Combine(_temp, "sessions");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "rollout-shadow.jsonl"),
            Session(Guid.NewGuid(), _temp, Now.AddMinutes(-10)) + "\n" +
            Usage(Now.AddMinutes(-5), Tokens(100, 20, 10, 4), Tokens(100, 20, 10, 4)) + "\n");
        var environment = new TestEnvironment(_temp);
        var operations = new OperationsOptions
        {
            CodexActivity = new CodexActivityOptions
            {
                LocalMode = CodexActivityLocalMode.Shadow, SessionsPath = root,
                WorkspacePath = _temp, WorktreesPath = _temp,
                CheckpointPath = "legacy.json", ShadowReportPath = "shadow.json"
            }
        };
        var provider = new AccountServer();
        var store = new CodexAnalyticsStore(Options.Create(new CodexAnalyticsOptions { DatabasePath = "history.db" }), environment);
        var source = new CodexActivitySource(Options.Create(operations), environment, new FixedClock(), provider,
            new CodexActivityHistoryAdapter(store));

        var reading = await source.ReadAsync(default);
        var data = Assert.IsType<CodexActivityData>(reading.Data);
        Assert.False(data.UsesSharedHistory);
        Assert.Equal(120, data.TodayTokens);
        Assert.Equal(77, data.Account!.LifetimeTokens);
        Assert.Equal(1, provider.Reads);
        Assert.True(source.LastLegacyScanBytes > 0);
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_temp, "shadow.json")));
        Assert.Equal(Now, report.RootElement.GetProperty("asOf").GetDateTimeOffset());
        Assert.Equal(14, report.RootElement.GetProperty("daily").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("today").GetProperty("delta").ValueKind);

        operations.CodexActivity.LocalMode = CodexActivityLocalMode.Legacy;
        var rollback = new CodexActivitySource(Options.Create(operations), environment, new FixedClock(), provider);
        Assert.Equal(120, Assert.IsType<CodexActivityData>((await rollback.ReadAsync(default)).Data).TodayTokens);
    }

    [Fact]
    public async Task UnavailableSharedHistoryKeepsProviderUsageAndNeverStartsLegacyScan()
    {
        Directory.CreateDirectory(Path.Combine(_temp, "invalidDb"));
        var environment = new TestEnvironment(_temp);
        var operations = Options.Create(new OperationsOptions
        {
            CodexActivity = new CodexActivityOptions
            {
                LocalMode = CodexActivityLocalMode.Shared, SessionsPath = _temp, CheckpointPath = "legacy.json"
            }
        });
        var provider = new AccountServer();
        var store = new CodexAnalyticsStore(Options.Create(new CodexAnalyticsOptions { DatabasePath = "invalidDb" }), environment);
        var source = new CodexActivitySource(operations, environment, new FixedClock(), provider, new CodexActivityHistoryAdapter(store));

        var reading = await source.ReadAsync(default);
        var data = Assert.IsType<CodexActivityData>(reading.Data);
        Assert.True(data.UsesSharedHistory);
        Assert.False(data.IsComplete);
        Assert.Null(data.TodayTokens);
        Assert.Null(data.SevenDayBreakdown);
        Assert.Empty(data.Days);
        Assert.Null(reading.ObservedAt);
        Assert.Equal(77, data.Account!.LifetimeTokens);
        Assert.Equal(1, provider.Reads);
        Assert.Equal(0, source.LastLegacyScanBytes);
        Assert.Equal(0, source.LastLegacyCheckpointBytes);
        Assert.False(File.Exists(Path.Combine(_temp, "legacy.json")));
    }

    [Fact]
    public async Task SharedModeRunsTheImporterWithAnalyticsPageDisabled()
    {
        var sessions = Path.Combine(_temp, "sessions");
        Directory.CreateDirectory(sessions);
        var id = Guid.NewGuid();
        var file = Path.Combine(sessions, $"rollout-{Now:yyyy-MM-dd'T'HH-mm-ss}-{id:D}.jsonl");
        var response = JsonSerializer.Serialize(new
        {
            timestamp = Now.AddMinutes(-1), type = "token_usage_record", payload = new
            {
                thread_id = id, response_id = "shared-disabled-page-reply", model = "gpt-6.2-astra",
                usage = new { input_tokens = 20, output_tokens = 4, cached_input_tokens = 2, reasoning_output_tokens = 1, total_tokens = 24 }
            }
        });
        await File.WriteAllTextAsync(file, Session(id, _temp, Now.AddMinutes(-2)) + "\n" + response + "\n");
        File.SetLastWriteTimeUtc(file, Now.AddMinutes(-1).UtcDateTime);

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = _temp });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Operations:CodexActivity:LocalMode"] = "Shared",
            ["Operations:CodexAnalytics:Enabled"] = "false",
            ["Operations:CodexAnalytics:CodexHome"] = _temp,
            ["Operations:CodexAnalytics:DatabasePath"] = "headless.sqlite",
            ["Operations:CodexMonitor:WorkspacePath"] = _temp,
            ["Operations:CodexMonitor:WorktreesPath"] = _temp
        });
        builder.Services.AddOptions<OperationsOptions>().Bind(builder.Configuration.GetSection("Operations"));
        builder.Services.AddOptions<CodexMonitorOptions>().Bind(builder.Configuration.GetSection(CodexMonitorOptions.Section));
        builder.Services.AddSingleton<TimeProvider>(new FixedClock());
        builder.Services.AddCodexHistory(builder.Configuration);
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var history = host.Services.GetRequiredService<CodexActivityHistoryAdapter>();
            CodexActivityData? data = null;
            for (var attempt = 0; attempt < 30; attempt++)
            {
                data = history.Read(Now, null);
                if (data.TodayTokens == 24) break;
                await Task.Delay(100);
            }
            Assert.Equal(24, data?.TodayTokens);
            Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), service => service is CodexQuotaImporter);
        }
        finally
        {
            await host.StopAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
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
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestEnvironment(string path) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "HomeOps.Tests";
        public string ContentRootPath { get; set; } = path;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class NoAppServer : ICodexAppServer
    {
        public Task<JsonElement?> ReadRateLimitsAsync(CancellationToken cancellationToken) => Task.FromResult<JsonElement?>(null);
        public Task<JsonElement?> ReadAccountUsageAsync(CancellationToken cancellationToken) => Task.FromResult<JsonElement?>(null);
    }

    private sealed class AccountServer : ICodexAppServer
    {
        public int Reads { get; private set; }
        public Task<JsonElement?> ReadRateLimitsAsync(CancellationToken cancellationToken) => Task.FromResult<JsonElement?>(null);
        public Task<JsonElement?> ReadAccountUsageAsync(CancellationToken cancellationToken)
        {
            Reads++;
            using var json = JsonDocument.Parse("""{"summary":{"lifetimeTokens":77}}""");
            return Task.FromResult<JsonElement?>(json.RootElement.Clone());
        }
    }
}
