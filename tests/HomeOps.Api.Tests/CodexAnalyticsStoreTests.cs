using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexAnalyticsStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private const string Root = "01a234a6-1e2d-76d3-991c-7dab826effa6";
    private const string Child = "01a23515-a6cc-7032-8882-c3c3b2f30ebd";
    private const string Grandchild = "01a23553-8d18-7802-aed6-2982910928fd";

    [Fact]
    public void PauseAndReplayPreserveAtomicRowsAndCursor()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var at = Now.AddHours(-2);
        var file = File("fixture", at.AddMinutes(-1), Now.AddMinutes(-10));
        var metadata = new CodexHistoryMetadata(Root, null, "root", @"C:\Private\workspace", null, at.AddMinutes(-1));
        var batch = Slice(metadata, at, "response-1", offset: 100);
        store.UpdateInventory(scratch.Path, [file], Now, true, null);
        store.SetPaused(true);

        Assert.False(store.Commit(file, batch, "HomeOps", Now, 1));
        var reopened = scratch.NewStore();
        Assert.True(reopened.GetStatus().Paused);
        Assert.Null(reopened.ReadCheckpoints()[file.Key].Cursor);
        reopened.SetPaused(false);

        Assert.True(reopened.Commit(file, batch, "HomeOps", Now, 1));
        Assert.True(reopened.Commit(file, batch, "HomeOps", Now, 1));
        Assert.Equal(100, reopened.ReadCheckpoints()[file.Key].Cursor!.Offset);
        using var read = reopened.OpenRead();
        Assert.Equal(1L, Scalar(read, "SELECT sum(responses) FROM usage_rows"));
        Assert.Equal(20L, Scalar(read, "SELECT sum(input) FROM usage_rows"));
        Assert.Equal(1L, Scalar(read, "SELECT count(*) FROM threads WHERE length(public_id)=24"));

        using var snapshot = read.BeginTransaction(deferred: true);
        Assert.Equal("complete", reopened.GetCoverage(read, at, Now, snapshot).Status);
    }

    [Fact]
    public void IncompleteTailCanRecoverAndConflictingResponseStaysDisclosed()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var at = Now.AddHours(-2);
        var file = File("fixture", at.AddMinutes(-1), Now.AddMinutes(-1));
        var metadata = new CodexHistoryMetadata(Root, null, "root", null, null, at.AddMinutes(-1));
        var batch = Slice(metadata, at, "response-1", offset: 100);
        store.UpdateInventory(scratch.Path, [file], Now, true, null);
        Assert.True(store.Commit(file, batch with { HasGap = true, CaughtUp = false }, "HomeOps", Now, 1));
        Assert.Contains("rolloutGap", store.GetStatus().Reasons);

        Assert.True(store.Commit(file, batch, "HomeOps", Now, 1));
        Assert.DoesNotContain("rolloutGap", store.GetStatus().Reasons);
        Assert.True(store.Commit(file, batch with { Responses = [batch.Responses[0] with { Output = 99 }] }, "HomeOps", Now, 1));
        Assert.True(store.Commit(file, batch, "HomeOps", Now, 1));
        Assert.Contains("conflictingResponseId", store.GetStatus().Reasons);
        using var read = store.OpenRead();
        Assert.Equal(4L, Scalar(read, "SELECT sum(output) FROM usage_rows"));
    }

    [Fact]
    public void ReparentsLateAncestorsAndCompactsWithoutDoubleCounting()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var at = Now.AddDays(-120);
        var root = File("root", at.AddMinutes(-3), at.AddMinutes(2));
        var child = File("child", at.AddMinutes(-2), at.AddMinutes(2));
        var grandchild = File("grandchild", at.AddMinutes(-1), at.AddMinutes(2));
        store.UpdateInventory(scratch.Path, [root, child, grandchild], Now, true, null);

        Assert.True(store.Commit(grandchild, Slice(new(Grandchild, Child, "fork", null, null, at), at, "third", 100), "HomeOps", Now, 1));
        Assert.True(store.Commit(child, Slice(new(Child, Root, "subagent", null, "research", at), at, "second", 100), "HomeOps", Now, 1));
        var old = Slice(new(Root, null, "root", null, null, at), at, "first", 100);
        Assert.True(store.Commit(root, old, "HomeOps", Now, 1));

        store.Retain(Now);
        using (var read = store.OpenRead())
        {
            Assert.Equal(0L, Scalar(read, "SELECT count(*) FROM responses"));
            Assert.Equal(3L, Scalar(read, "SELECT sum(responses) FROM usage_rows WHERE at_ms IS NULL"));
            Assert.Equal(Root, Scalar(read, "SELECT root_id FROM threads WHERE relation='fork'"));
        }

        Assert.True(store.Commit(root, old, "HomeOps", Now, 1));
        store.Retain(Now);
        using (var read = store.OpenRead())
            Assert.Equal(3L, Scalar(read, "SELECT sum(responses) FROM usage_rows"));
        Assert.Contains("sealedDayNeedsRebuild", store.GetStatus().Reasons);
    }

    private static CodexAnalyticsFile File(string id, DateTimeOffset created, DateTimeOffset written) =>
        new(id, id, id, 100, created.ToUnixTimeMilliseconds(), written.ToUnixTimeMilliseconds());

    private static CodexHistorySlice Slice(CodexHistoryMetadata metadata, DateTimeOffset at, string id, long offset) =>
        new(metadata, new(Offset: offset, ScanOffset: offset, ObservedLength: offset),
            [new(id, at, "test-model", "high", 20, 10, 4, 2)], (int)offset, offset, true, false, false);

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("homeops-codex-analytics-").FullName;

        internal CodexAnalyticsStore NewStore() => new(Options.Create(new CodexAnalyticsOptions
        {
            DatabasePath = System.IO.Path.Combine(Path, "analytics.sqlite")
        }), new TestEnvironment { ContentRootPath = Path });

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
