using System.Reflection;
using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexCreditTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ChargesOnlyDisjointTokenPartsAndUsesOnlyApplicablePrices()
    {
        const string model = "gpt-6.2-astra";
        decimal? Estimate(string? speed, DateTimeOffset instant) => CodexCreditRateCard.Estimate(model, speed,
            instant.ToUnixTimeMilliseconds(), "", 1_000_000, 250_000, 200_000);

        Assert.Equal(352.5m, Estimate("standard", Day));
        Assert.Equal(352.5m, Estimate(null, Day));
        Assert.Equal(705m, Estimate("fast", Day));
        Assert.Equal(1057.5m, Estimate("ultrafast", Day));
        Assert.Null(Estimate("flex", Day));
        Assert.Null(Estimate("standard", Day.AddDays(-30)));
        var transition = new DateTimeOffset(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(1057.5m, Estimate("ultrafast", transition.AddMilliseconds(-1)));
        Assert.Equal(2115m, Estimate("ultrafast", transition));
        Assert.Null(CodexCreditRateCard.Estimate(model, "ultrafast", null, "2027-03-01", 100, 0, 100));
        Assert.Null(CodexCreditRateCard.Estimate("gpt-5.6-sol", null, Day.AddDays(-7).ToUnixTimeMilliseconds(), "", 100, 0, 100));
        Assert.NotEmpty(CodexCreditRateCard.Info.Rates);
    }

    [Fact]
    public void VersionOneMigrationPreservesUsageAndReturnsPricedComparisons()
    {
        SQLitePCL.Batteries_V2.Init();
        var directory = Directory.CreateTempSubdirectory("homeops-codex-credit-").FullName;
        try
        {
            var environment = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = directory
            }).Environment;
            var options = new CodexAnalyticsOptions { DatabasePath = "credits.sqlite" };
            using (var v1 = new SqliteConnection("Data Source=" + Path.Combine(directory, options.DatabasePath)))
            {
                v1.Open();
                using var setup = v1.CreateCommand();
                // Use the frozen version-one schema to verify an actual on-disk upgrade.
                setup.CommandText = (string)typeof(CodexAnalyticsStore).GetField("Schema",
                    BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()! + """

                    PRAGMA user_version=1;
                    INSERT INTO threads(id,public_id,root_id,relation,project) VALUES('t','000000000000000000000001','t','root','HomeOps');
                    INSERT INTO responses VALUES(x'01','t','2026-12-04',$at,'gpt-6.2-astra','high',1000000,250000,200000,100000);
                    INSERT INTO responses VALUES(x'02','t','2026-12-04',$at+1,'unpriced','high',1,0,1,1);
                    INSERT INTO daily_usage VALUES('2026-10-04','t','gpt-6-luna','low',1000000,0,1000000,0,3);
                    """;
                setup.Parameters.AddWithValue("$at", Day.ToUnixTimeMilliseconds());
                setup.ExecuteNonQuery();
            }
            var store = new CodexAnalyticsStore(Options.Create(options), environment);
            using var db = store.OpenRead();
            using var snapshot = db.BeginTransaction(deferred: true);
            var range = new CodexAnalyticsRange(Day, Day.AddMilliseconds(1));
            var after = range with { From = range.To, To = range.To.AddMilliseconds(1) };
            var archived = new CodexAnalyticsRange(Day.AddMonths(-2), Day.AddMonths(-2).AddDays(1));
            var intervals = CodexAnalyticsQueries.ReadCreditIntervals(db, [after, range, archived, new(Day.AddDays(1), Day.AddDays(2))], snapshot);
            Assert.Equal(1, intervals[0].Responses);
            Assert.Null(intervals[0].EstimatedCredits);
            Assert.Equal(352.5m, intervals[1].EstimatedCredits);
            Assert.Equal(1, intervals[1].RatedResponses);
            Assert.Equal(1, intervals[1].AssumedSpeedResponses);
            Assert.Equal(100_000, intervals[1].Reasoning);
            Assert.Equal(15m, intervals[2].EstimatedCredits);
            Assert.Equal(3, intervals[2].RatedResponses);
            Assert.Equal(0, intervals[3].Responses);
            Assert.Null(intervals[3].EstimatedCredits);

            var selection = new CodexAnalyticsSelection(new(Day, Day.AddDays(1)), range, "hour", "estimatedCredits",
                new Dictionary<string, string> { ["speed"] = "unknown", ["project"] = "HomeOps" }, ["model", "speed"]);
            var usage = CodexAnalyticsQueries.ReadUsage(store, db, selection, selection.Range, "hour", snapshot);
            Assert.Equal(352.5m, usage.Totals.EstimatedCredits);
            Assert.Equal(2, usage.Totals.Responses);
            Assert.Equal(352.5m, Assert.Single(usage.Series).Totals.EstimatedCredits);
            Assert.Equal("gpt-6.2-astra", usage.Groups["model"][0].Key);
            Assert.Equal("unknown", Assert.Single(usage.Groups["speed"]).Key);
            Assert.Equal(352.5m, Assert.Single(CodexAnalyticsQueries.ReadSessions(db, selection, 10, null, snapshot).Rows).Totals.EstimatedCredits);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MetadataReplayPreservesVerifiedTokenCoverageAndDisclosesNewFileChanges()
    {
        SQLitePCL.Batteries_V2.Init();
        var recent = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero);
        var directory = Directory.CreateTempSubdirectory("homeops-codex-credit-replay-").FullName;
        try
        {
            var environment = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
            {
                ContentRootPath = directory
            }).Environment;
            var options = new CodexAnalyticsOptions { DatabasePath = "credits.sqlite" };
            using (var v1 = new SqliteConnection("Data Source=" + Path.Combine(directory, options.DatabasePath)))
            {
                v1.Open();
                using var setup = v1.CreateCommand();
                setup.CommandText = (string)typeof(CodexAnalyticsStore).GetField("Schema",
                    BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()! + """

                    PRAGMA user_version=1;
                    UPDATE import_state SET observed_ms=$later,inventory_complete=1 WHERE id=1;
                    INSERT INTO threads(id,public_id,root_id,relation,project) VALUES('t','000000000000000000000001','t','root','HomeOps');
                    INSERT INTO responses VALUES(x'01','t',date($at/1000,'unixepoch'),$at,'gpt-6.2-astra','high',100,25,20,10);
                    INSERT INTO import_files(file_key,name_key,expected_size,created_ms,written_ms,present,cursor,thread_id,
                        offset,scan_offset,observed_size,scanned_ms,caught_up)
                    VALUES('f','n',100,$at,$at,1,'{}','t',100,100,100,$later,1);
                    """;
                setup.Parameters.AddWithValue("$at", recent.ToUnixTimeMilliseconds());
                setup.Parameters.AddWithValue("$later", recent.AddHours(1).ToUnixTimeMilliseconds());
                setup.ExecuteNonQuery();
            }

            var store = new CodexAnalyticsStore(Options.Create(options), environment);
            var file = new CodexAnalyticsFile("f", "n", "unused", 100, recent.ToUnixTimeMilliseconds(), recent.ToUnixTimeMilliseconds());
            Assert.Null(store.ReadCheckpoints()["f"].Cursor);
            Verify("complete", 100);
            var metadata = new CodexHistoryMetadata("t", null, "root", null, null, recent);
            var partial = new CodexHistorySlice(metadata, new(Offset: 20, ScanOffset: 20, ObservedLength: 100),
                [], 20, 100, false, false, false);
            Assert.True(store.Commit(file, partial, "HomeOps", recent.AddHours(2), 1));
            Assert.Equal(20, store.ReadCheckpoints()["f"].Cursor!.Offset);
            Verify("complete", 100);

            var changed = file with { Size = 101, WrittenMs = recent.AddHours(3).ToUnixTimeMilliseconds() };
            store.UpdateInventory(directory, [changed], recent.AddHours(3), true, null);
            Verify("partial", 100);
            var finished = partial with
            {
                Cursor = new(Offset: 101, ScanOffset: 101, ObservedLength: 101),
                TargetLength = 101,
                CaughtUp = true
            };
            Assert.True(store.Commit(changed, finished, "HomeOps", recent.AddHours(3), 1));
            Verify("complete", 101);

            void Verify(string expected, long bytes)
            {
                using var db = store.OpenRead();
                Assert.Equal(expected, store.GetCoverage(db, recent, recent.AddMinutes(2)).Status);
                Assert.Equal(bytes, store.GetStatus().BytesProcessed);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HistoryRolloutUsesOwnedSpeedSettingsWithPerResponseOverrideAcrossCheckpoints()
    {
        const string owner = "01a234a6-1e2d-76d3-991c-7dab826effa6";
        const string other = "01a234a6-1e2d-76d3-991c-7dab826effa7";
        const string at = "2026-12-04T00:00:00.001Z";
        var root = Directory.CreateTempSubdirectory("homeops-codex-speed-").FullName;
        try
        {
            var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
            var file = Path.Combine(sessions, "rollout-2026-12-04T01-00-00-" + owner + ".jsonl");
            string Settings(string threadId, string tier) => JsonSerializer.Serialize(new
            {
                timestamp = at, type = "event_msg", payload = new
                {
                    type = "thread_settings_applied", thread_id = threadId, thread_settings = new { service_tier = tier }
                }
            });
            string Response(string id, string? tier) => JsonSerializer.Serialize(new
            {
                timestamp = at, type = "token_usage_record", payload = new
                {
                    response_id = id, thread_id = owner, service_tier = tier, model = "gpt-6.2-sol", usage = new
                    { input_tokens = 20, cached_input_tokens = 5, output_tokens = 3, reasoning_output_tokens = 2, total_tokens = 23 }
                }
            });
            var meta = JsonSerializer.Serialize(new { timestamp = at, type = "session_meta", payload = new { id = owner, source = "cli" } });
            File.WriteAllText(file, string.Join("\n", meta, Settings(owner, "priority"), Settings(other, "ultrafast"),
                Response("first", null), ""));
            var first = CodexHistoryRollout.Read(root, file, null, CodexHistoryRollout.MinByteBudget, default);
            Assert.Equal("fast", Assert.Single(first.Responses).Speed);
            var cursor = JsonSerializer.Deserialize<CodexHistoryCursor>(JsonSerializer.Serialize(first.Cursor));

            File.AppendAllText(file, string.Join("\n", Response("next", null), Response("override", "ultrafast"),
                Settings(owner, "default"), Response("standard", null), ""));
            var continued = CodexHistoryRollout.Read(root, file, cursor, CodexHistoryRollout.MinByteBudget, default);
            Assert.Equal(new[] { "fast", "ultrafast", "standard" }, continued.Responses.Select(row => row.Speed));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
