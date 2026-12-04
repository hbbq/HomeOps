using System.Security.Cryptography;
using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace HomeOps.Api.Tests;

public sealed class CodexMonitorSourceTests(ITestOutputHelper output)
{
    private const string Root = "a0000000-0000-0000-0000-000000000001";
    private const string Child = "a0000000-0000-0000-0000-000000000002";
    private const string Other = "a0000000-0000-0000-0000-000000000003";

    [Fact]
    public void ReadsWalWithoutChangingDataAndFindsOlderChildren()
    {
        using var scratch = new Scratch();
        using var state = OpenFixture(scratch.Path, "state_5.sqlite", """
            CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT, cwd TEXT, source TEXT,
                updated_at_ms INTEGER, agent_path TEXT, agent_nickname TEXT, agent_role TEXT,
                tokens_used INTEGER, project_id TEXT, attached_thread_parent_id TEXT);
            CREATE INDEX recent_threads ON threads(updated_at_ms);
            CREATE TABLE thread_spawn_edges (parent_thread_id TEXT, child_thread_id TEXT PRIMARY KEY);
            CREATE INDEX child_edges ON thread_spawn_edges(parent_thread_id);
            CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT);
            INSERT INTO projects VALUES ('p', 'Test project');
            """);
        Execute(state, """
            INSERT INTO threads VALUES ($root, 'rollout-root.jsonl', 'workspace', 'vscode', 700000000000,
                NULL, NULL, NULL, 21, 'p', NULL);
            INSERT INTO threads VALUES ($child, 'rollout-child.jsonl', 'workspace',
                '{"subagent":{"thread_spawn":{"parent_thread_id":"a0000000-0000-0000-0000-000000000001"}}}',
                600000000000, '/root/check', 'Tester', 'reviewer', 12, NULL, NULL);
            INSERT INTO threads VALUES ($other, 'rollout-other.jsonl', 'workspace', 'exec', 600000000000,
                NULL, NULL, NULL, 1, NULL, NULL);
            INSERT INTO thread_spawn_edges VALUES ($root, $child);
            """);
        using var history = OpenFixture(scratch.Path, "thread_history_1.sqlite", """
            CREATE TABLE thread_turns (thread_id TEXT, turn_id TEXT, status TEXT, rollout_ordinal INTEGER,
                started_at INTEGER, completed_at INTEGER, duration_ms INTEGER, PRIMARY KEY (thread_id, turn_id));
            CREATE INDEX turn_order ON thread_turns(thread_id, rollout_ordinal);
            """);
        Execute(history, """
            INSERT INTO thread_turns VALUES ($child, 'older', 'failed', 1, 600000000, 600000002, 2000);
            INSERT INTO thread_turns VALUES ($child, 'latest', 'completed', 2, 600000003, 600000006, 3000);
            """);

        var before = FileHashes(scratch.Path);
        var batch = new CodexSqliteReader().Read(scratch.Path, DateTimeOffset.FromUnixTimeSeconds(650000000),
            new HashSet<string>(), CancellationToken.None);

        Assert.Null(batch.Error);
        Assert.True(batch.Complete);
        Assert.True(batch.TurnHistoryAvailable);
        var root = Assert.Single(batch.Threads, row => row.Id == Root);
        Assert.Equal("root", root.Relation);
        Assert.Equal("Test project", root.Project);
        var child = Assert.Single(batch.Threads, row => row.Id == Child);
        Assert.Equal(Root, child.ParentId);
        Assert.Equal("subagent", child.Relation);
        Assert.Equal("Tester", child.Nickname);
        Assert.Equal("latest", child.Turn?.Id);
        Assert.Equal("completed", child.Turn?.Outcome);
        Assert.Equal(3000, child.Turn?.DurationMs);
        Assert.DoesNotContain(batch.Threads, row => row.Id == Other);
        Assert.Equal(before, FileHashes(scratch.Path));
    }

    [Fact]
    public void MissingWalSidecarsAreNeverCreated()
    {
        using var scratch = new Scratch();
        var file = Path.Combine(scratch.Path, "state_5.sqlite");
        File.WriteAllText(file, "SQLite fixture without sidecars");

        var batch = new CodexSqliteReader().Read(scratch.Path, DateTimeOffset.UtcNow, new HashSet<string>(),
            CancellationToken.None);

        Assert.Empty(batch.Threads);
        Assert.Equal("stateUnavailable", batch.Error);
        Assert.Single(Directory.GetFiles(scratch.Path));
    }

    [Fact]
    public void UnknownAppServerStatusStaysUnknownAndRuntimeCannotBeAssignedToAnotherThread()
    {
        using var root = JsonDocument.Parse($$$$"""
            {"thread":{"id":"{{{{Root}}}}","status":{"type":"futureStatus","activeFlags":["waitingOnApproval"]}}}
            """);
        Assert.Null(CodexDaemonReader.TryReadRuntime(root.RootElement, Child));
        var unknown = Assert.IsType<CodexRuntime>(CodexDaemonReader.TryReadRuntime(root.RootElement, Root));
        Assert.Equal("unknown", unknown.Status);
        Assert.Empty(unknown.Flags);

        using var child = JsonDocument.Parse($$$$"""
            {"thread":{"id":"{{{{Child}}}}","status":{"type":"active","activeFlags":["futureFlag","waitingOnUserInput"]},"name":"Test — title","cwd":"C:\\Work Space"}}
            """);
        var active = Assert.IsType<CodexRuntime>(CodexDaemonReader.TryReadRuntime(child.RootElement, Child));
        Assert.Equal("active", active.Status);
        Assert.Equal("waitingOnUserInput", Assert.Single(active.Flags));
        Assert.Equal("Test — title", active.Name);
        Assert.Equal(@"C:\Work Space", active.Cwd);
    }

    [Fact]
    public void ReadsExplicitSqliteNameSeparatelyFromTheBoundedCliPreview()
    {
        using var scratch = new Scratch();
        using var db = OpenFixture(scratch.Path, "state_5.sqlite", """
            CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT, cwd TEXT, source TEXT,
                updated_at_ms INTEGER, name TEXT, title TEXT, preview TEXT);
            CREATE TABLE thread_spawn_edges (parent_thread_id TEXT, child_thread_id TEXT);
            """);
        Execute(db, """
            INSERT INTO threads VALUES ($root, 'rollout-root.jsonl', 'workspace', 'vscode', 700000000000,
                'Avstämning — ”Fas 1”', 'Full first message', 'CLI conversation preview');
            INSERT INTO threads VALUES ($child, 'rollout-child.jsonl', 'workspace', 'vscode', 700000000000,
                NULL, 'Full first message', hex(zeroblob(600)));
            """);

        var batch = new CodexSqliteReader().Read(scratch.Path, DateTimeOffset.FromUnixTimeSeconds(650000000),
            new HashSet<string>(), CancellationToken.None);

        var root = Assert.Single(batch.Threads, row => row.Id == Root);
        Assert.Equal("Avstämning — ”Fas 1”", root.Name);
        Assert.Equal("CLI conversation preview", root.Title);
        Assert.Equal(1024, Assert.Single(batch.Threads, row => row.Id == Child).Title?.Length);
    }

    [Fact]
    public void UsesNewestCompleteNameIndexRowByFileOrderAndRefreshesAfterAppend()
    {
        using var scratch = new Scratch();
        var index = Path.Combine(scratch.Path, "session_index.jsonl");
        File.WriteAllText(index,
            IndexRow(Root, "Originaltitel", "2026-12-04T10:01:00Z") +
            IndexRow(Child, "Barnets titel", "2026-12-04T10:02:00Z") +
            IndexRow(Root, "Nytt namn — även med ”citat”", "2026-12-04T10:00:00Z") +
            "{malformed}\n" + IndexRow(Root, "Oskriven rad", "2026-12-04T10:04:00Z").TrimEnd());
        var reader = new CodexSessionTitleIndex();
        var now = DateTimeOffset.Parse("2026-12-04T10:05:00Z");
        var candidates = new HashSet<string> { Root };

        var first = Assert.Single(reader.Read(scratch.Path, candidates, now, CancellationToken.None));
        Assert.Equal("Nytt namn — även med ”citat”", first.Value.Value);
        Assert.Equal("sessionIndex", first.Value.Evidence.Source);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T10:00:00Z"), first.Value.Evidence.EventAt);

        File.AppendAllText(index, "\n");
        var second = Assert.Single(reader.Read(scratch.Path, candidates, now.AddSeconds(1), CancellationToken.None));
        Assert.Equal("Oskriven rad", second.Value.Value);

        File.AppendAllText(index, IndexRow(Root, "", "2026-12-04T10:06:00Z"));
        Assert.Empty(reader.Read(scratch.Path, candidates, now.AddSeconds(2), CancellationToken.None));
    }

    [Fact]
    public async Task ComparesRealLocalTitleSourcesWhenExplicitlyRequested()
    {
        var home = Environment.GetEnvironmentVariable("HOMEOPS_CODEX_TITLE_VERIFY_HOME");
        if (string.IsNullOrWhiteSpace(home)) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var runtime = new CodexDaemonReader();
        var daemon = await runtime.ReadAsync(home, new HashSet<string>(), timeout.Token);
        Assert.NotEmpty(daemon.Threads);
        var now = DateTimeOffset.UtcNow;
        var sqlite = new CodexSqliteReader().Read(home, now.AddHours(-24), daemon.Threads.Keys.ToHashSet(), timeout.Token);
        var index = new CodexSessionTitleIndex().Read(home, sqlite.Threads.Select(row => row.Id).ToHashSet(), now, timeout.Token);
        var roots = sqlite.Threads.Where(row => row.Relation == "root" &&
            row.Cwd?.Contains("ProjectActuate", StringComparison.OrdinalIgnoreCase) == true).ToArray();
        var liveNames = roots.Where(row => daemon.Threads.GetValueOrDefault(row.Id)?.Name is { Length: > 0 }).ToArray();
        Assert.NotEmpty(liveNames);
        Assert.Contains(liveNames, row => daemon.Threads[row.Id].Name == row.Name &&
            index.TryGetValue(row.Id, out var item) && item.Value == row.Name);
        output.WriteLine($"ProjectActuate roots {roots.Length}; daemon names {liveNames.Length}; matching all three sources " +
            $"{liveNames.Count(row => daemon.Threads[row.Id].Name == row.Name && index.GetValueOrDefault(row.Id)?.Value == row.Name)}.");
    }

    private static string IndexRow(string id, string name, string at) =>
        JsonSerializer.Serialize(new { id, thread_name = name, updated_at = at }) + "\n";

    private static SqliteConnection OpenFixture(string folder, string name, string sql)
    {
        SQLitePCL.Batteries_V2.Init();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, name),
            Pooling = false
        }.ConnectionString);
        db.Open();
        Execute(db, "PRAGMA journal_mode=WAL;");
        Execute(db, sql);
        return db;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$root", Root);
        command.Parameters.AddWithValue("$child", Child);
        command.Parameters.AddWithValue("$other", Other);
        command.ExecuteNonQuery();
    }

    private static string[] FileHashes(string folder) =>
        // The fixture uses a writer in this process, which shares SQLite read marks with the reader.
        Directory.GetFiles(folder).Where(file => !file.EndsWith("-shm", StringComparison.Ordinal)).Order().Select(file =>
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Path.GetFileName(file) + ":" + Convert.ToHexString(SHA256.HashData(stream));
        }).ToArray();

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("homeops-codex-source-").FullName;

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Path))
                File.Delete(file);
            Directory.Delete(Path);
        }
    }
}
