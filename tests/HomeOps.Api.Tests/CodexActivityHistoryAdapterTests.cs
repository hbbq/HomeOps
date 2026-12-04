using System.Text.Json;
using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexActivityHistoryAdapterTests
{
    [Fact]
    public void ProjectsDailyAndHourlyStockholmActivityIncludingBothFallBackHours()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var now = new DateTimeOffset(2026, 10, 25, 2, 25, 0, TimeSpan.Zero);
        var from = new DateTimeOffset(2026, 10, 11, 22, 0, 0, TimeSpan.Zero);
        var midnight = new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero);
        var created = from.AddMinutes(-1);
        var file = File("fixture", created, now.AddMinutes(-2));
        var imported = new[]
        {
            Response("outside", from.AddMilliseconds(-1), input: 5),
            Response("first", from, input: 10),
            Response("previous-day", midnight.AddMilliseconds(-1), input: 20),
            Response("midnight", midnight, input: 25),
            Response("first02", midnight.AddHours(2).AddMinutes(15), input: 30),
            Response("second02", midnight.AddHours(3).AddMinutes(15), input: 40),
            Response("cutoff", now.AddSeconds(-3), input: 60),
            Response("future", now.AddSeconds(1), input: 80)
        };
        var observed = now.AddSeconds(-3);
        store.UpdateInventory(scratch.Path, [file], observed, true, null);
        Assert.True(store.Commit(file, Slice(created, imported), "HomeOps", now, 1));

        var data = new CodexActivityHistoryAdapter(store).Read(now, null);
        Assert.Equal(observed, data.ObservedThrough);
        Assert.True(data.IsComplete);
        Assert.True(data.FourteenDayHistoryComplete);
        Assert.Equal(14, data.ComparisonDays.Length);
        Assert.Equal(10, data.ComparisonDays[0].Breakdown!.InputTokens);
        Assert.Equal(20, data.ComparisonDays[^2].Breakdown!.InputTokens);
        Assert.Equal(95, data.TodayBreakdown!.InputTokens);
        Assert.Equal(95 + 3 * 4, data.TodayTokens);
        Assert.Equal(70 + 2 * 4, data.Hours.Single(hour => hour.Hour == 2).Tokens);
        Assert.Equal(25 + 4, data.Hours.Single(hour => hour.Hour == 0).Tokens);
        Assert.Equal(new[] { 0, 1, 2, 3 }, data.Hours.Select(hour => hour.Hour));
        Assert.Equal("HomeOps", Assert.Single(data.Projects).Name);
        Assert.Equal(1, data.TodaySessions);
        Assert.Equal("gpt-6.2-sol", Assert.Single(data.Models).Name);
        Assert.Equal(7, data.Days.Length);
        Assert.DoesNotContain("ComparisonDays", JsonSerializer.Serialize(data));
    }

    [Fact]
    public void PausedBackfillOmitsUnprovenZerosAndReopenShowsNewResponsesOnce()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var created = now.AddDays(-20);
        var known = File("known", created, now.AddDays(-1));
        var pending = File("pending", now.AddMinutes(-60), now.AddMinutes(-5));
        store.UpdateInventory(scratch.Path, [known, pending], now, true, null);
        Assert.True(store.Commit(known, Slice(created, [Response("yesterday", now.AddDays(-1), input: 100)]), "HomeOps", now, 1));
        store.SetPaused(true);
        var pendingSlice = Slice(now.AddMinutes(-60), [Response("today", now.AddMinutes(-5), input: 500)], Guid.NewGuid().ToString("D"));
        Assert.False(store.Commit(pending, pendingSlice, "HomeOps", now, 1));

        var reopened = scratch.NewStore();
        var adapter = new CodexActivityHistoryAdapter(reopened);
        var account = new CodexActivityAccount(80, null, null, null, null, null, now);
        var before = adapter.Read(now, account);
        Assert.Same(account, before.Account);
        Assert.False(before.IsComplete);
        Assert.Null(before.TodayTokens);
        Assert.Null(before.TodayBreakdown);
        Assert.DoesNotContain(before.Hours, row => row.Hour == 12);
        Assert.Null(before.ComparisonDays[^1].Breakdown);
        Assert.True(before.ComparisonDays[^1].Partial);
        Assert.DoesNotContain(before.Days, day => day.Date == new DateOnly(2026, 12, 4));
        Assert.Contains("importPending", before.CoverageReasons);
        Assert.Equal(104, before.SevenDayTokens);

        reopened.SetPaused(false);
        Assert.True(reopened.Commit(pending, pendingSlice, "HomeOps", now, 1));
        Assert.True(reopened.Commit(pending, pendingSlice, "HomeOps", now, 1));
        var after = adapter.Read(now, account);
        Assert.True(after.IsComplete);
        Assert.Equal(504, after.TodayTokens);
        Assert.Equal(608, after.SevenDayTokens);
    }

    [Fact]
    public void RepeatedHourNeedsCoverageOfBothOccurrencesToConfirmZero()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var now = new DateTimeOffset(2026, 10, 25, 2, 25, 0, TimeSpan.Zero);
        var created = now.AddDays(-20);
        var established = File("established", created, created.AddMinutes(2));
        var pending = File("pending", new DateTimeOffset(2026, 10, 25, 1, 15, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.Zero));
        store.UpdateInventory(scratch.Path, [established, pending], now, true, null);
        Assert.True(store.Commit(established, Slice(created, []), "HomeOps", now, 1));

        var data = new CodexActivityHistoryAdapter(store).Read(now, null);
        Assert.Contains(data.Hours, row => row.Hour == 1 && row.Tokens == 0);
        Assert.DoesNotContain(data.Hours, row => row.Hour == 2);
        Assert.DoesNotContain(data.Hours, row => row.Hour == 4);
        Assert.Null(data.TodayTokens);
    }

    [Fact]
    public void RetainsVerifiedSubtotalsOnStaleInventoryAndDoesNotConfirmLegacyOnlyUsage()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var created = now.AddDays(-20);
        var known = File("known", created, now.AddMinutes(-20));
        var legacy = File("legacy", now.AddMinutes(-30), now.AddMinutes(-8));
        var observed = now.AddMinutes(-5);
        store.UpdateInventory(scratch.Path, [known, legacy], observed, true, null);
        Assert.True(store.Commit(known, Slice(created, [Response("known", now.AddMinutes(-20), input: 20)]), "HomeOps", observed, 1));
        Assert.True(store.Commit(legacy, Slice(now.AddMinutes(-30), [], Guid.NewGuid().ToString("D")) with { HasGap = true },
            "HomeOps", observed, 1));

        var data = new CodexActivityHistoryAdapter(store).Read(now, null);
        Assert.Equal(observed, data.ObservedThrough);
        Assert.False(data.IsComplete);
        Assert.False(data.FourteenDayHistoryComplete);
        Assert.Empty(data.FourteenDayHistory);
        Assert.Contains("afterLastObservation", data.CoverageReasons);
        Assert.Contains("rolloutGap", data.CoverageReasons);
        Assert.Equal(24, data.TodayTokens);
        Assert.Equal(24, Assert.Single(data.Hours.Where(hour => hour.Tokens > 0)).Tokens);
        Assert.DoesNotContain(data.Hours, row => row.Hour == 13);
        Assert.True(data.ComparisonDays[^1].Partial);
        Assert.Equal(24, data.ComparisonDays[^1].Breakdown!.TotalTokens);
    }

    private static CodexAnalyticsFile File(string id, DateTimeOffset created, DateTimeOffset written) =>
        new(id, id, id, 100, created.ToUnixTimeMilliseconds(), written.ToUnixTimeMilliseconds());

    private static CodexHistoryResponse Response(string id, DateTimeOffset at, long input) =>
        new(id, at, "gpt-6.2-sol", "high", input, 1, 4, 2);

    private static CodexHistorySlice Slice(DateTimeOffset created, IReadOnlyList<CodexHistoryResponse> responses, string? id = null) =>
        new(new(id ?? "01a234a6-1e2d-76d3-991c-7dab826effa6", null, "root", null, null, created),
            new(Offset: 100, ScanOffset: 100, ObservedLength: 100), responses, 100, 100, true, false, false);

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("homeops-codex-activity-history-").FullName;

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
