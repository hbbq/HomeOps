using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexActivityDataTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private const string Root = "01a234a6-1e2d-76d3-991c-7dab826effa6";
    private const string Child = "01a23515-a6cc-7032-8882-c3c3b2f30ebd";
    private static readonly Dictionary<string, string> NoFilters = [];

    [Fact]
    public void MigrationReplayKeepsTokenCoverageAndAddsDeduplicatedActivity()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var from = Now.AddHours(-2);
        var file = File("root", from, from.AddMinutes(6));
        store.UpdateInventory(scratch.Path, [file], Now, true, null);
        var root = new CodexHistoryMetadata(Root, null, "root", null, null, from);
        var before = Slice(root, from.AddMinutes(1));
        Assert.True(store.Commit(file, before, "HomeOps", Now, 1));
        scratch.RollBackSchemaForFixture();
        store = scratch.NewStore();
        var range = new CodexAnalyticsRange(from, from.AddMinutes(5));
        Assert.Equal("activityImportPending", Assert.Single(CodexAgentActivityData.Read(store, range, NoFilters).Coverage.Reasons));
        Assert.Equal("complete", store.GetStatus().Coverage);
        Assert.Null(store.ReadCheckpoints()["root"].Cursor);

        var eventStart = new CodexActivityLogEvent("turnStart", from.AddMinutes(1), "private-turn");
        var first = before with { Activity = [eventStart], CaughtUp = false,
            Cursor = before.Cursor with { Offset = 4, ScanOffset = 4 } };
        Assert.True(store.Commit(file, first, "HomeOps", Now, 1));
        store = scratch.NewStore();
        Assert.Equal(4, store.ReadCheckpoints()["root"].Cursor!.Offset);
        Assert.Equal("complete", store.GetStatus().Coverage);
        var finish = before with { Activity = [eventStart, new("turnEnd", from.AddMinutes(4), "private-turn")] };
        Assert.True(store.Commit(file, finish, "HomeOps", Now, 1));
        Assert.True(store.Commit(file, finish, "HomeOps", Now, 1));
        using var read = store.OpenRead();
        using var query = read.CreateCommand();
        query.CommandText = "SELECT count(*) FROM responses";
        Assert.Equal(1L, query.ExecuteScalar());
        var result = CodexAgentActivityData.Read(store, range, NoFilters);
        Assert.Equal("complete", result.Coverage.Status);
        Assert.Equal(new[] { "turnStart", "turnEnd" }, result.Events.Select(row => row.Event.Kind));
        Assert.All(result.Events, row => Assert.NotEqual("private-turn", row.Event.Key));
        Assert.Single(result.Events.Select(row => row.Event.Key).Distinct());
    }

    [Fact]
    public void TimelineReadBootstrapsObservedStateWithinGenerationAndKeepsParentAliases()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var from = Now.AddHours(-2);
        var root = File("root", from.AddMinutes(-1), from.AddMinutes(6));
        var child = File("child", from.AddMinutes(1), from.AddMinutes(6));
        store.UpdateInventory(scratch.Path, [root, child], Now, true, null);
        var rootMetadata = new CodexHistoryMetadata(Root, null, "root", null, null, from.AddMinutes(-1));
        var childMetadata = new CodexHistoryMetadata(Child, Root, "subagent", null, "review", from.AddMinutes(1));
        Assert.True(store.Commit(child, Slice(childMetadata, from.AddMinutes(1)) with { Responses = [], Activity = [] }, "HomeOps", Now, 1));
        Assert.True(store.Commit(root, Slice(rootMetadata, from) with { Activity = [
            new("spawnResult", from.AddMinutes(1), "call", RelatedId: Child, Target: "/root/review")
        ] }, "HomeOps", Now, 1));
        var alias = CodexMonitorProjection.PublicId(Root);
        var childAlias = CodexMonitorProjection.PublicId(Child);
        store.RecordObservedActivity("generation1", from.AddMinutes(-8), "complete", [new(alias, "active", "running")]);
        store.RecordObservedActivity("generation1", from.AddSeconds(-30), "complete", [new(alias, "active", "waitingOnUserInput")]);
        store.RecordObservedActivity("generation1", from.AddSeconds(30), "complete", []);
        store.RecordObservedActivity("generation2", from.AddSeconds(50), "partial", []);
        store.RecordObservedActivity("generation2", from.AddSeconds(80), "complete", [new(childAlias, "active", "running")]);

        var report = CodexAgentActivityData.Read(store, new(from, from.AddMinutes(2)), NoFilters, alias);
        var entry = Assert.Single(report.Events);
        Assert.Equal(childAlias, entry.Event.RelatedId);
        Assert.Equal(alias, report.Threads.Single(thread => thread.Id == childAlias).ParentId);
        Assert.Equal("waitingOnUserInput", Assert.Single(report.Observations[0].Changes).Activity);
        Assert.Empty(report.Observations.First(point => point.Generation == "generation2").Changes);
        Assert.Contains(report.Observations, point => point.Generation == "generation2" &&
            point.Changes.SingleOrDefault()?.Id == childAlias);
        Assert.Empty(CodexAgentActivityData.Read(store, new(from, from.AddMinutes(2)), new Dictionary<string, string> { ["project"] = "Other" }).Events);
    }

    [Fact]
    public void VersionThreeMetadataReplayKeepsUsageAndActivityAndUpdatesDisplayDimensionsOnly()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var from = Now.AddHours(-2);
        var file = File("root", from, from.AddMinutes(6));
        var metadata = new CodexHistoryMetadata(Root, null, "root", null, null, from);
        var before = Slice(metadata, from.AddMinutes(1)) with
        {
            Activity = [new("turnStart", from.AddMinutes(1), "turn")],
            Responses = [new("response", from.AddMinutes(1), "gpt-6.2-astra", "high", 20, 10, 4, 2, "standard")]
        };
        store.UpdateInventory(scratch.Path, [file], Now, true, null);
        Assert.True(store.Commit(file, before, "HomeOps", Now, 1));
        scratch.DropMetadataForFixture();

        store = scratch.NewStore();
        Assert.Null(store.ReadCheckpoints()["root"].Cursor);
        var range = new CodexAnalyticsRange(from, from.AddMinutes(5));
        Assert.Equal("complete", CodexAgentActivityData.Read(store, range, NoFilters).Coverage.Status);
        var enriched = before with { Metadata = metadata with
        {
            ActivityOrigin = "Interaktiv",
            ActivityProject = "Flera BQ-projekt"
        } };
        Assert.True(store.Commit(file, enriched with
        {
            CaughtUp = false,
            Cursor = enriched.Cursor with { Offset = 20, ScanOffset = 20 }
        }, "HomeOps", Now, 1));
        Assert.Equal("complete", store.GetStatus().Coverage);
        Assert.True(store.Commit(file, enriched, "HomeOps", Now, 1));
        Assert.Equal(100, store.ReadCheckpoints()["root"].Cursor!.Offset);

        using var read = store.OpenRead();
        using var query = read.CreateCommand();
        query.CommandText = """
            SELECT project,activity_project,activity_origin,
                (SELECT count(*) FROM activity_events),
                (SELECT count(*) FROM responses WHERE speed='standard')
            FROM threads
            """;
        using var row = query.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal("HomeOps", row.GetString(0));
        Assert.Equal("Flera BQ-projekt", row.GetString(1));
        Assert.Equal("Interaktiv", row.GetString(2));
        Assert.Equal(1, row.GetInt64(3));
        Assert.Equal(1, row.GetInt64(4));
    }

    private static CodexAnalyticsFile File(string id, DateTimeOffset created, DateTimeOffset written) =>
        new(id, id, id, 100, created.ToUnixTimeMilliseconds(), written.ToUnixTimeMilliseconds());

    private static CodexHistorySlice Slice(CodexHistoryMetadata metadata, DateTimeOffset at) =>
        new(metadata, new(Offset:100, ScanOffset:100, ObservedLength:100),
            [new("response", at, "test-model", "high", 20, 10, 4, 2)], 100, 100, true, false, false);

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("homeops-codex-activity-").FullName;
        private string Database => System.IO.Path.Combine(Path, "analytics.sqlite");
        internal CodexAnalyticsStore NewStore() => new(Options.Create(new CodexAnalyticsOptions { DatabasePath = Database }),
            new TestEnvironment { ContentRootPath = Path });

        internal void RollBackSchemaForFixture()
        {
            DropMetadataForFixture();
            using var db = new SqliteConnection("Data Source=" + Database);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE activity_events;
                ALTER TABLE import_files DROP COLUMN activity_replay;
                ALTER TABLE import_files DROP COLUMN activity_scanned_ms;
                ALTER TABLE import_files DROP COLUMN activity_reason;
                ALTER TABLE import_files DROP COLUMN activity_issue;
                PRAGMA user_version=2;
                """;
            command.ExecuteNonQuery();
        }

        internal void DropMetadataForFixture()
        {
            using var db = new SqliteConnection("Data Source=" + Database);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                ALTER TABLE threads DROP COLUMN activity_origin;
                ALTER TABLE threads DROP COLUMN activity_project;
                ALTER TABLE import_files DROP COLUMN activity_metadata_replay;
                PRAGMA user_version=3;
                """;
            command.ExecuteNonQuery();
            SqliteConnection.ClearAllPools();
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Path, true);
        }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "HomeOps";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
