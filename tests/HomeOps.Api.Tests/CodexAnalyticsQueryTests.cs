using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexAnalyticsQueryTests
{
    private const string Root = "000000000000000000000001";
    private const string Child = "000000000000000000000002";
    private const string Other = "000000000000000000000003";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-02T01:21:43.592Z");
    private static readonly DateTimeOffset End = Start.AddDays(1);

    [Fact]
    public void ComparisonUsesOneResolutionAndRejectsUnsupportedMetricOrTimestamp()
    {
        var query = new Dictionary<string, StringValues>
        {
            ["from"] = "2026-12-02T01:21:43.592Z", ["to"] = "2026-12-03T01:21:43.592Z",
            ["compareFrom"] = "2026-11-02T01:21:43.592Z", ["compareTo"] = "2026-11-26T01:21:43.592Z",
            ["project"] = "HomeOps", ["model"] = "gpt-6.2-sol", ["metric"] = "uncachedInput",
            ["groupBy"] = "root,session"
        };
        Assert.True(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out var selection));
        Assert.Equal("day", CodexAnalyticsQueries.EffectiveBucket(selection, End));
        Assert.Equal("HomeOps", selection.Filters["project"]);
        Assert.Equal("gpt-6.2-sol", selection.Filters["model"]);
        Assert.Equal(new[] { "root", "session" }, selection.GroupBy);
        query["groupBy"] = "project,project";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
        query["groupBy"] = "invalid";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
        query.Remove("groupBy");
        query["metric"] = "credits";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
        query["metric"] = "estimatedCredits";
        query["speed"] = "standard";
        Assert.True(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out selection));
        Assert.Equal("standard", selection.Filters["speed"]);
        query["speed"] = "auto";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
        query.Remove("speed");
        query["metric"] = "responses";
        query["to"] = "2026-12-03T01:21:43";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
        query["to"] = "2026-12-03T01:21:43.5921Z";
        Assert.False(CodexAnalyticsQueries.TrySelection(new QueryCollection(query), End, out _));
    }

    [Fact]
    public void FiltersAreCombinedAndCursorIsStableForTiedTimestamps()
    {
        using var connection = SampleDatabase();
        var selection = new CodexAnalyticsSelection(new(Start, End), null, "hour", "total",
            new Dictionary<string, string> { ["project"] = "HomeOps", ["root"] = Root, ["model"] = "sol" });
        using var snapshot = connection.BeginTransaction(deferred: true);
        var first = CodexAnalyticsQueries.ReadSessions(connection, selection, 1, null, snapshot);
        var row = Assert.Single(first.Rows);
        Assert.Equal(Root, row.Id);
        Assert.Equal(21, row.Totals.Total);
        Assert.Equal(5, row.Totals.UncachedInput);
        Assert.NotNull(first.NextCursor);

        var second = CodexAnalyticsQueries.ReadSessions(connection, selection, 1, first.NextCursor, snapshot);
        row = Assert.Single(second.Rows);
        Assert.Equal(Child, row.Id);
        Assert.Equal(Root, row.ParentId);
        Assert.Equal(1, row.Totals.Responses);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public void HistoricalDailyRowsOnlyCountWhenTheWholeUtcDayIsSelected()
    {
        using var connection = SampleDatabase();
        var archive = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        var selection = new CodexAnalyticsSelection(new(archive, archive.AddDays(1)), null, "day", "total",
            new Dictionary<string, string> { ["session"] = Other });
        var fullDay = CodexAnalyticsQueries.ReadSessions(connection, selection, 50, null);
        var row = Assert.Single(fullDay.Rows);
        Assert.Equal(4, row.Totals.Responses);
        Assert.Null(row.LastResponseAt);
        var clipped = selection with { Range = new(archive.AddHours(1), archive.AddDays(1)) };
        Assert.Empty(CodexAnalyticsQueries.ReadSessions(connection, clipped, 50, null).Rows);
    }

    [Fact]
    public void MissingRootFallsBackToSessionPublicIdentityAndUnknownFilterStillMatchesNullRole()
    {
        using var connection = SampleDatabase();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE threads SET root_id='missing' WHERE id='three';";
            command.ExecuteNonQuery();
        }

        var selection = new CodexAnalyticsSelection(new(Start, End), null, "hour", "total",
            new Dictionary<string, string> { ["root"] = Other, ["role"] = "unknown" });
        var result = CodexAnalyticsQueries.ReadSessions(connection, selection, 50, null);
        var row = Assert.Single(result.Rows);
        Assert.Equal(Other, row.Id);
        Assert.Equal(Other, row.RootId);
    }

    [Fact]
    public void ClippedArchiveOnlyAffectsMatchingUsageAndWholeDaySupportsSessionGrouping()
    {
        const string threadId = "01a234a6-1e2d-76d3-991c-7dab826effa6";
        var day = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        var directory = Directory.CreateTempSubdirectory("homeops-codex-query-").FullName;
        try
        {
            var environment = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = directory
            }).Environment;
            var store = new CodexAnalyticsStore(Options.Create(new CodexAnalyticsOptions()), environment);
            var file = new CodexAnalyticsFile("file", "file", "file", 100, day.ToUnixTimeMilliseconds(),
                day.AddHours(2).ToUnixTimeMilliseconds());
            var metadata = new CodexHistoryMetadata(threadId, null, "root", null, null, day);
            var batch = new CodexHistorySlice(metadata, new(Offset: 100, ScanOffset: 100, ObservedLength: 100),
                [new("response", day.AddHours(1), "sol", "high", 20, 15, 1, 1)], 100, 100, true, false, false);
            store.UpdateInventory(directory, [file], End, true, null);
            Assert.True(store.Commit(file, batch, "HomeOps", End, 1));
            store.Retain(End);

            using var connection = store.OpenRead();
            using var snapshot = connection.BeginTransaction(deferred: true);
            var selection = new CodexAnalyticsSelection(new(day, day.AddDays(1)), null, "day", "uncachedInput",
                new Dictionary<string, string> { ["project"] = "HomeOps" }, ["session"]);
            var offset = TimeSpan.FromHours(2);
            var wholeDay = new CodexAnalyticsRange(day.ToOffset(offset), day.AddDays(1).ToOffset(offset));
            var whole = CodexAnalyticsQueries.ReadUsage(store, connection, selection, wholeDay, "day", snapshot);
            Assert.Equal(5, whole.Totals.UncachedInput);
            Assert.Equal(CodexMonitorProjection.PublicId(threadId), Assert.Single(whole.Groups["session"]).Key);

            var clipped = selection.Range with { From = day.AddMinutes(10) };
            var matching = CodexAnalyticsQueries.ReadUsage(store, connection, selection, clipped, "day", snapshot);
            Assert.Equal(0, matching.Totals.Responses);
            Assert.Equal("unknown", matching.Coverage.Status);
            Assert.Contains("archiveDayBoundary", matching.Coverage.Reasons);

            var other = selection with { Filters = new Dictionary<string, string> { ["project"] = "Other" } };
            var unrelated = CodexAnalyticsQueries.ReadUsage(store, connection, other, clipped, "day", snapshot);
            Assert.Equal(0, unrelated.Totals.Responses);
            Assert.DoesNotContain("archiveDayBoundary", unrelated.Coverage.Reasons);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SqliteConnection SampleDatabase()
    {
        SQLitePCL.Batteries_V2.Init();
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE threads (id TEXT, public_id TEXT, parent_id TEXT, root_id TEXT,
                relation TEXT, project TEXT, role TEXT, created_ms INTEGER);
            CREATE TABLE responses (day TEXT, at_ms INTEGER, thread_id TEXT, model TEXT, effort TEXT,
                input INTEGER, cached_input INTEGER, output INTEGER, reasoning INTEGER);
            CREATE TABLE daily_usage (day TEXT, thread_id TEXT, model TEXT, effort TEXT,
                input INTEGER, cached_input INTEGER, output INTEGER, reasoning INTEGER, responses INTEGER);
            INSERT INTO threads VALUES
                ('one',$root,NULL,'one','root','HomeOps',NULL,$from),
                ('two',$child,'one','one','subagent','HomeOps','review',$from),
                ('three',$other,NULL,'three','root','Other',NULL,$from);
            INSERT INTO responses VALUES
                ('2026-12-02',$from,'one','sol','high',20,15,1,1),
                ('2026-12-02',$from,'two','sol','medium',11,0,2,0),
                ('2026-12-02',$from,'two','astra','high',12,0,3,0),
                ('2026-12-02',$from,'three','sol','high',13,0,4,0),
                ('2026-12-03',$to,'one','sol','high',14,0,5,0);
            INSERT INTO daily_usage VALUES
                ('2026-08-01','three','sol','high',30,20,10,5,4);
            ALTER TABLE responses ADD COLUMN speed TEXT;
            ALTER TABLE daily_usage ADD COLUMN speed TEXT;
            """;
        command.Parameters.AddWithValue("$root", Root);
        command.Parameters.AddWithValue("$child", Child);
        command.Parameters.AddWithValue("$other", Other);
        command.Parameters.AddWithValue("$from", Start.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$to", End.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
        return connection;
    }
}
