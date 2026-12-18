using HomeOps.Api.History.Baselines;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class UsageReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Start = Now.AddHours(-2);
    private const string Root = "01a234a6-1e2d-76d3-991c-7dab826effa6";
    private const string Child = "01a23515-a6cc-7032-8882-c3c3b2f30ebd";

    [Fact]
    public void ReadsHalfOpenWindowsAndCountsDistinctSessionsOnce()
    {
        using var scratch = new Scratch();
        var root = File("root", Start.AddDays(-1), Now);
        var child = File("child", Start, Now);
        scratch.Inventory(Now, root, child);
        var responses = new[] { Response("first", Start), Response("second", Start.AddHours(1)),
            Response("at-cutoff", Now) };
        scratch.Commit(root, Root, responses);
        scratch.Commit(root, Root, responses);
        scratch.Commit(child, Child, [Response("third", Start.AddHours(1))]);

        var snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Equal(Now, snapshot.Watermark);
        Assert.Equal(new UsageWindow(72, 2), snapshot.Read(Start, Now));
        Assert.Equal(new UsageWindow(24, 1), snapshot.Read(Start, Start.AddHours(1)));
        Assert.Equal(new UsageWindow(48, 2), snapshot.Read(Start.AddTicks(1), Now));
        Assert.Equal(new UsageWindow(0, 0), snapshot.Read(Start.AddMinutes(1), Start.AddMinutes(30)));
        Assert.Equal("prehistory", snapshot.Read(Start.AddDays(-2), Start).Exclusion);
        Assert.Equal("afterLastObservation", snapshot.Read(Start, Now.AddTicks(1)).Exclusion);
    }

    [Fact]
    public void LateResponsesChangeRevisionAndEarlierSnapshotsKeepTheirInputs()
    {
        using var scratch = new Scratch();
        var root = File("root", Start.AddDays(-1), Now);
        scratch.Inventory(Now, root);
        scratch.Commit(root, Root, [Response("initial", Start)]);
        var cutoff = Now.AddMinutes(-10);
        var original = UsageReader.Load(scratch.Store, cutoff, Now, default);

        scratch.Commit(root, Root, [Response("later", cutoff)]);
        var beyondCutoff = UsageReader.Load(scratch.Store, cutoff, Now, default);
        Assert.Equal(original.Revision, beyondCutoff.Revision);

        scratch.Commit(root, Root, [Response("late-import", Start.AddMinutes(1))]);
        var revised = UsageReader.Load(scratch.Store, cutoff, Now, default);
        Assert.NotEqual(original.Revision, revised.Revision);
        Assert.Equal(new UsageWindow(24, 1), original.Read(Start, cutoff));
        Assert.Equal(new UsageWindow(48, 1), revised.Read(Start, cutoff));

        scratch.Commit(root, Root, [Response("initial", Start) with { Output = 99 }]);
        var conflicted = UsageReader.Load(scratch.Store, cutoff, Now, default);
        Assert.NotEqual(revised.Revision, conflicted.Revision);
        Assert.Equal("conflictingResponseId", conflicted.Read(Start, cutoff).Exclusion);
    }

    [Fact]
    public void RejectsRelevantGapsAndStaleOrIncompleteInventory()
    {
        using var scratch = new Scratch();
        var root = File("root", Start.AddDays(-1), Now);
        var pending = File("pending", Start.AddMinutes(1), Now);
        scratch.Inventory(Now, root, pending);
        scratch.Commit(root, Root, []);

        var snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Equal(new UsageWindow(0, 0), snapshot.Read(Start, Start.AddMinutes(1)));
        Assert.Equal("importPending", snapshot.Read(Start, Now).Exclusion);

        scratch.Store.ReportInventoryUnavailable(Now, "inventoryUnavailable");
        snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Equal("inventoryUnavailable", snapshot.Read(Start, Now).Exclusion);

        var muchLater = Now.AddMinutes(3);
        snapshot = UsageReader.Load(scratch.Store, muchLater, muchLater, default);
        Assert.Equal("stale", snapshot.Read(Start, Now).Exclusion);
    }

    [Fact]
    public void LegacyCountersCannotSupplyUsageAndMixedRolloutIsDisclosed()
    {
        using var scratch = new Scratch();
        var root = File("root", Start.AddDays(-1), Now);
        scratch.Inventory(Now, root);
        scratch.Commit(root, Root, [], legacy: true, gap: true);
        var snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Equal("legacyCountersOnly", snapshot.Read(Start, Now).Exclusion);

        scratch.Commit(root, Root, [Response("verified", Start)], legacy: true, reset: true);
        snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Contains("mixedLegacyRollout", snapshot.Reasons);
        Assert.Equal(new UsageWindow(24, 1), snapshot.Read(Start, Now));
    }

    [Fact]
    public void CompactedDaysSupplyOnlyAlignedWholeDays()
    {
        using var scratch = new Scratch();
        var day = new DateTimeOffset(Now.UtcDateTime.Date.AddDays(-91), TimeSpan.Zero);
        var root = File("root", day.AddDays(-1), day.AddHours(12));
        scratch.Inventory(Now, root);
        scratch.Commit(root, Root, [Response("morning", day.AddHours(1)), Response("noon", day.AddHours(12))]);
        scratch.Store.Retain(Now);

        var snapshot = UsageReader.Load(scratch.Store, day.AddDays(1), Now, default);
        Assert.Equal(new UsageWindow(48, 1), snapshot.Read(day, day.AddDays(1)));
        Assert.Equal("archiveDayBoundary", snapshot.Read(day.AddHours(1), day.AddDays(1)).Exclusion);
        var replay = UsageReader.Load(scratch.Store, day.AddHours(12), Now, default);
        Assert.Equal("archiveDayBoundary", replay.Read(day, day.AddHours(12)).Exclusion);
    }

    [Fact]
    public void MissingStoreIsNeverCreatedByTheReader()
    {
        using var scratch = new Scratch();
        var snapshot = UsageReader.Load(scratch.Store, Now, Now, default);
        Assert.Null(snapshot.Watermark);
        Assert.Equal("usageStoreUnavailable", snapshot.Read(Start, Now).Exclusion);
        Assert.Empty(Directory.GetFileSystemEntries(scratch.Path));
    }

    private static CodexAnalyticsFile File(string id, DateTimeOffset created, DateTimeOffset written) =>
        new(id, id, id, 100, created.ToUnixTimeMilliseconds(), written.ToUnixTimeMilliseconds());

    private static CodexHistoryResponse Response(string id, DateTimeOffset at) =>
        new(id, at, "test-model", "high", 20, 10, 4, 2);

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("homeops-usage-reader-").FullName;
        internal CodexAnalyticsStore Store { get; }

        internal Scratch()
        {
            var environment = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = Path
            }).Environment;
            Store = new CodexAnalyticsStore(Options.Create(new CodexAnalyticsOptions
            {
                DatabasePath = System.IO.Path.Combine(Path, "analytics.sqlite")
            }), environment);
        }

        internal void Inventory(DateTimeOffset at, params CodexAnalyticsFile[] files) =>
            Store.UpdateInventory(Path, files, at, true, null);

        internal void Commit(CodexAnalyticsFile file, string thread, CodexHistoryResponse[] responses,
            bool legacy = false, bool gap = false, bool reset = false)
        {
            var metadata = new CodexHistoryMetadata(thread, thread == Child ? Root : null,
                thread == Child ? "subagent" : "root", null, null, DateTimeOffset.FromUnixTimeMilliseconds(file.CreatedMs));
            var cursor = new CodexHistoryCursor(Offset: 100, ScanOffset: 100, ObservedLength: 100,
                SawLegacyUsage: legacy, SawUsage: responses.Length != 0);
            Assert.True(Store.Commit(file, new(metadata, cursor, responses, 100, 100, true, gap, reset), null, Now, 1));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Path, true);
        }
    }
}
