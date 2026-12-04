using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;
using Xunit.Abstractions;

namespace HomeOps.Api.Tests;

public sealed class CodexMonitorProjectionTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SeparatesStatesAndIncludesRecentFinishedRootsWithAllObservedChildren()
    {
        var running = new CodexTurn("t1", "inProgress", Now.AddMinutes(-4), null, null);
        var done = new CodexTurn("t2", "completed", Now.AddHours(-2), Now.AddHours(-1), 3600000);
        var old = new CodexTurn("t3", "interrupted", Now.AddHours(-26), Now.AddHours(-25), 3600000);
        var rows = new[] { Row("root", null, running), Row("waiting", "root", running),
            Row("early", "root", old), Row("recent", null, done), Row("old", null, old), Row("broken", null, running) };
        var runtime = new CodexDaemonBatch(new()
        {
            ["root"] = new("active", []),
            ["waiting"] = new("active", ["waitingOnApproval"]),
            ["early"] = new("notLoaded", []),
            ["broken"] = new("notLoaded", [])
        }, true);

        var projected = CodexMonitorProjection.Build(rows, runtime, Now, true, new([], true), Now,
            true, true, false, null, null, Now, 24);

        Assert.Equal(4, projected.Length);
        Assert.Equal(2, projected.Count(row => row.ParentId is null));
        Assert.Contains(projected, row => row.ThreadStatus.Value == "active" && row.Activity.Value == "waitingOnApproval");
        Assert.Contains(projected, row => row.ThreadStatus.Value == "notLoaded" && row.Activity.Value == "unknown" &&
            row.LatestTurn?.Value.Outcome == "interrupted");
        Assert.Contains(projected, row => row.ParentId is null && row.LatestTurn?.Value.Outcome == "completed");
        Assert.All(projected, row => Assert.DoesNotContain("private", row.Id, StringComparison.Ordinal));
    }

    [Fact]
    public void StaleDaemonDataCannotConfirmAnActiveThread()
    {
        var done = new CodexTurn("t2", "completed", Now.AddHours(-2), Now.AddHours(-1), null);
        var rows = new[] { Row("recent", null, done) };
        var runtime = new CodexDaemonBatch(new() { ["recent"] = new("active", []) }, true);
        var projected = CodexMonitorProjection.Build(rows, runtime, Now.AddMinutes(-2), false, new([], true), Now,
            true, true, false, null, null, Now, 24);
        Assert.Equal("unknown", Assert.Single(projected).ThreadStatus.Value);
        Assert.Equal("completed", projected[0].LatestTurn?.Value.Outcome);
    }

    [Fact]
    public async Task ReadsRealLocalSourcesWhenExplicitlyRequested()
    {
        var home = Environment.GetEnvironmentVariable("HOMEOPS_CODEX_MONITOR_VERIFY_HOME");
        if (string.IsNullOrWhiteSpace(home)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var daemon = await new CodexDaemonReader().ReadAsync(home, new HashSet<string>(), timeout.Token);
        Assert.NotEmpty(daemon.Threads);
        var now = DateTimeOffset.UtcNow;
        var sqlite = new CodexSqliteReader().Read(home, now.AddHours(-24), daemon.Threads.Keys.ToHashSet(), timeout.Token);
        Assert.NotEmpty(sqlite.Threads);
        var candidates = sqlite.Threads.OrderByDescending(row => daemon.Threads.GetValueOrDefault(row.Id)?.Status == "active").ToArray();
        var logs = new CodexRolloutReader(TimeProvider.System).Read(home, candidates, false, timeout.Token);
        Assert.NotEmpty(logs.Threads);
        output.WriteLine($"Daemon threads {daemon.Threads.Count}, active {daemon.Threads.Count(item => item.Value.Status == "active")}; SQLite threads {sqlite.Threads.Count}, agent links {sqlite.Threads.Count(item => item.ParentId is not null)}; JSONL facts {logs.Threads.Count}.");
    }

    [Fact]
    public async Task MeasuresRealLocalCollectorWhenExplicitlyRequested()
    {
        var home = Environment.GetEnvironmentVariable("HOMEOPS_CODEX_MONITOR_VERIFY_HOME");
        var root = Environment.GetEnvironmentVariable("HOMEOPS_CODEX_MONITOR_VERIFY_CONTENT");
        if (string.IsNullOrWhiteSpace(home) || string.IsNullOrWhiteSpace(root) ||
            !int.TryParse(Environment.GetEnvironmentVariable("HOMEOPS_CODEX_MONITOR_VERIFY_SECONDS"), out var seconds))
            return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 900) + 35));
        var hostBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = root
        });
        hostBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Operations:CodexMonitor:Enabled"] = "true",
            ["Operations:CodexMonitor:IncludeTaskText"] = "true",
            ["Operations:CodexMonitor:CodexHome"] = home
        });
        hostBuilder.Services.AddSingleton(TimeProvider.System);
        hostBuilder.Services.AddCodexMonitor(hostBuilder.Configuration);
        using var host = hostBuilder.Build();
        var collector = host.Services.GetRequiredService<CodexMonitorCollector>();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var privateMemory = process.PrivateMemorySize64;
        var managedMemory = GC.GetTotalMemory(true);
        var maxPrivate = privateMemory;
        var maxManaged = managedMemory;
        var elapsed = Stopwatch.StartNew();
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var lags = new List<double>();
        var freshCycles = 0;
        var lastRevision = "";
        var textObserved = false;
        await host.StartAsync(timeout.Token);
        while (elapsed.Elapsed.TotalSeconds < Math.Clamp(seconds, 10, 900))
        {
            await Task.Delay(250, timeout.Token);
            if (collector.Snapshot is not { } sample || sample.Revision == lastRevision) continue;
            lastRevision = sample.Revision;
            if (sample.Sources.Any(source => source.Source == "appServer" && source.ObservedAt.HasValue)) freshCycles++;
            textObserved |= sample.Threads.Any(row => row.Tasks.Any(task => task.Text is not null));
            foreach (var row in sample.Threads)
            {
                if (row.LastActivity is not { Evidence.Source: "jsonl" } activity ||
                    seen.TryGetValue(row.Id, out var previous) && previous >= activity.Value) continue;
                seen[row.Id] = activity.Value;
                var lag = (DateTimeOffset.UtcNow - activity.Value).TotalSeconds;
                if (lag >= 0 && lag < 20) lags.Add(lag);
            }
            process.Refresh();
            maxPrivate = Math.Max(maxPrivate, process.PrivateMemorySize64);
            maxManaged = Math.Max(maxManaged, GC.GetTotalMemory(false));
        }

        await host.StopAsync(timeout.Token);
        process.Refresh();
        var cpuPercent = (process.TotalProcessorTime - cpu).TotalSeconds / elapsed.Elapsed.TotalSeconds * 100;
        lags.Sort();
        var p95 = lags.Count == 0 ? "-" : lags[(int)Math.Ceiling(lags.Count * .95) - 1].ToString("F2");
        output.WriteLine($"Duration {elapsed.Elapsed.TotalSeconds:F0}s; CPU {cpuPercent / Environment.ProcessorCount:F3}% host ({cpuPercent:F3}% of one core); private peak growth {(maxPrivate - privateMemory) / 1048576d:F1} MiB; managed peak growth {(maxManaged - managedMemory) / 1048576d:F1} MiB; JSONL visibility p95 {p95}s ({lags.Count} events); snapshots with daemon observations {freshCycles}; task text observed {textObserved}.");
        Assert.True(freshCycles > 0);
    }

    [Fact]
    public void NormalizesProjectActuateAndResolvesLinkedWorktreeAndAnExternalDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sandbox = Directory.CreateTempSubdirectory("homeops-monitor-projects-");
        try
        {
            var workspace = Path.Combine(sandbox.FullName, "BQ");
            var worktrees = Path.Combine(sandbox.FullName, "Worktrees");
            var project = Path.Combine(workspace, "ProjectActuate");
            var worktree = Path.Combine(worktrees, "custom-linked-name");
            Directory.CreateDirectory(Path.Combine(project, ".git", "worktrees", "sample"));
            Directory.CreateDirectory(worktree);
            File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(project, ".git", "worktrees", "sample")}");
            var resolver = new CodexMonitorProjects(workspace, worktrees);
            resolver.BeginCycle(Now);
            var working = CodexMonitorProjects.WorkingDirectory(@"\\?\" + project + @"\src");
            Assert.Equal(Path.Combine(project, "src"), working);
            Assert.Equal("ProjectActuate", resolver.Resolve(working, null));
            Assert.Equal("ProjectActuate", resolver.Resolve(Path.Combine(worktree, "src"), null));
            Assert.Equal("Other folder", resolver.Resolve(@"C:\other\Other folder", null));
            Assert.Equal("Registered · Project", resolver.Resolve(working, "Registered · Project"));
        }
        finally
        {
            var relative = Path.GetRelativePath(Path.GetTempPath(), sandbox.FullName);
            if (!Path.IsPathRooted(relative) && !relative.Contains(Path.DirectorySeparatorChar) &&
                relative.StartsWith("homeops-monitor-projects-", StringComparison.Ordinal))
                sandbox.Delete(recursive: true);
        }
    }

    [Fact]
    public void RenamedTitleAndWorkingDirectoryUseLiveEvidenceAndOtherSourcesFillGaps()
    {
        var running = new CodexTurn("t1", "inProgress", Now.AddMinutes(-4), null, null);
        var rows = new[] { Row("root", null, running) with { Name = "SQLite name", Title = "Prompt preview" },
            Row("agent", "root", running) with { AgentPath = "/root/nested/one", Title = "Agent prompt" } };
        var runtime = new CodexDaemonBatch(new() { ["root"] = new("active", [], "Nytt namn · 2", "/work/current") }, true);
        var titles = new Dictionary<string, CodexValue<string>> { ["root"] =
            new("Index name", new("sessionIndex", Now, Now, "fresh")) };

        var live = Build(runtime, true, titles);
        Assert.Equal("Nytt namn · 2", live[0].Title?.Value);
        Assert.Equal("appServer", live[0].Title?.Evidence.Source);
        Assert.Equal("/work/current", live[0].Cwd);
        Assert.Equal("Example", live[0].Project);
        Assert.Null(live[1].Title);
        Assert.Equal("/root/nested/one", live[1].AgentPath);

        var fallback = Build(new(new() { ["root"] = new("active", []) }, true), false, titles);
        Assert.Equal("Index name", fallback[0].Title?.Value);
        var stored = Build(new(new() { ["root"] = new("active", []) }, true), true, []);
        Assert.Equal("SQLite name", stored[0].Title?.Value);

        CodexLiveThread[] Build(CodexDaemonBatch data, bool fresh, Dictionary<string, CodexValue<string>> index) =>
            CodexMonitorProjection.Build(rows, data, Now, true, new([], true), Now,
                fresh, true, false, null, null, Now, 24, index);
    }

    [Fact]
    public void TreeTokensIncludeFinishedAndNestedAgentsButExcludeForksAndUnverifiedIndex()
    {
        var running = new CodexTurn("active", "inProgress", Now.AddHours(-2), null, null);
        var done = new CodexTurn("done", "completed", Now.AddHours(-3), Now.AddHours(-1), null);
        var rows = new[] { Row("root", null, running), Row("child", "root", done), Row("nested", "child", done),
            Row("indexed", "root", done) with { IndexedTokens = 400 },
            Row("fork", "root", done) with { Relation = "fork" }, Row("fork-agent", "fork", done) };
        var runtime = new CodexDaemonBatch(new() { ["root"] = new("active", []) }, true);
        var facts = new Dictionary<string, CodexRolloutFacts> { ["root"] = Usage(20), ["child"] = Usage(10),
            ["nested"] = Usage(5), ["fork"] = Usage(700), ["fork-agent"] = Usage(650) };
        var projected = CodexMonitorProjection.Build(rows, runtime, Now, true, new(facts, true), Now,
            true, true, false, null, null, Now, 24);
        var root = Assert.Single(projected.Where(row => row.ParentId is null));
        Assert.Equal(20, root.Tokens?.Value.Total);
        Assert.Equal(35, root.TreeTokens?.Value.Total);
        Assert.Equal("partial", root.TreeTokens?.Value.Coverage);

        var fork = Assert.Single(projected.Where(row => row.Relation == "fork"));
        Assert.Null(fork.TreeTokens);
        Assert.Equal(6, projected.Length);

        CodexRolloutFacts Usage(long total) =>
            new(null, Now, null, null, null, null, null, null, null,
                new(1, total, 0, 0, 0, Now, "complete"), [], true, Now);
    }

    [Fact]
    public void RootOrderDependsOnCreationOrCompletionAndNotOnActivityOrResponseOrder()
    {
        var running = new CodexTurn("running", "inProgress", Now.AddMinutes(-4), null, null);
        var done = new CodexTurn("done", "completed", Now.AddHours(-2), Now.AddMinutes(-1), null);
        var rows = new[] { Row("first", null, running) with { Project = "First", CreatedAt = Now.AddDays(-2) },
            Row("second", null, running) with { Project = "Second", CreatedAt = Now.AddDays(-1) },
            Row("recent", null, done) with { Project = "Recent" },
            Row("older", null, done with { EndedAt = Now.AddHours(-1) }) with { Project = "Older" } };
        var runtime = new CodexDaemonBatch(new() { ["first"] = new("active", []), ["second"] = new("active", []) }, true);
        var first = Projects(rows);
        var changed = Projects(rows.Reverse().Select(row => row with
        {
            UpdatedAt = row.Id == "first" ? Now.AddMinutes(-3) : Now,
            IndexedTokens = row.Id == "second" ? 9_000_000 : 6
        }).ToArray());

        Assert.Equal(new[] { "First", "Second", "Recent", "Older" }, first);
        Assert.Equal(first, changed);

        string?[] Projects(CodexThreadRecord[] source) => CodexMonitorProjection.Build(source, runtime, Now, true,
                new([], true), Now, true, true, false, null, null, Now, 24)
            .Select(row => row.Project).ToArray();
    }

    private static CodexThreadRecord Row(string id, string? parent, CodexTurn turn) =>
        new(id, parent, parent is null ? "root" : "subagent", null, @"X:\private", "Example", null, null, null,
            null, null, Now.AddDays(-1), turn.EndedAt ?? turn.StartedAt, null, turn);
}
