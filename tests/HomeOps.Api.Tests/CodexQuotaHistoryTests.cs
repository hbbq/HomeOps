using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexQuotaHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ImportsBothHistoricalReadingsAndDeduplicatesAcrossRestartAndLegacyMirror()
    {
        using var scratch = new Scratch();
        var before = Now.AddHours(-2);
        var after = before.AddMinutes(2);
        var reset = Now.AddDays(4);
        var line = Row(before, after, reset);
        using var agent = new MemoryStream(Encoding.UTF8.GetBytes(line + "\n" + line + "\n"));
        var batch = CodexQuotaImporter.ReadAgentBatch(agent, null, 1, Now, CancellationToken.None);
        Assert.Equal(4, batch.Points.Length);
        Assert.All(batch.Points, point =>
        {
            Assert.Equal(10080, point.WindowMinutes);
            Assert.StartsWith("account-", point.AccountScope);
            Assert.DoesNotContain("private-account-id", point.AccountScope);
        });
        Assert.Equal(9.25m, batch.Points[0].Balance);
        Assert.Equal(3, batch.Points[0].ResetCreditsAvailable);

        var store = scratch.NewStore();
        store.Import(CodexQuotaStore.AgentImport, batch.Points, batch.Checkpoint, null, Now);
        store = scratch.NewStore();
        Assert.Equal(agent.Length, store.GetCheckpoint(CodexQuotaStore.AgentImport)!.Offset);
        store.Import(CodexQuotaStore.AgentImport, batch.Points, batch.Checkpoint, null, Now);

        using var v1 = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Version = 1,
            Points = new[]
            {
                Legacy("agentController", before, reset, 40),
                Legacy("appServer", before.AddMinutes(1), reset, 41),
                Legacy("appServer", after.AddMinutes(1), null, 42)
            }
        })));
        store.Import(CodexQuotaStore.HomeOpsImport, CodexQuotaImporter.ReadLegacyPoints(v1), null, null, Now);
        var result = store.Read(before.AddMinutes(-1), Now);
        Assert.Equal(4, result.Points.Length);
        Assert.Equal(2, result.Points.Count(point => point.Source == "agentController"));
        var inferred = Assert.Single(result.Points, point => point.DurationEvidence == "matchingSchedule");
        Assert.Equal(10080, inferred.WindowMinutes);
        Assert.Equal(CodexQuotaStore.LegacyScope, inferred.AccountScope);
        Assert.Null(inferred.ResetCreditsAvailable);
        var unknown = Assert.Single(result.Points, point => point.WindowMinutes is null);
        Assert.Null(unknown.ResetsAt);
        Assert.Null(unknown.Balance);
        Assert.Contains("windowDurationUnknown", result.Coverage.Reasons);
        Assert.Equal("unknown", store.Read(Now.AddDays(-40), Now.AddDays(-39)).Coverage.Status);
    }

    [Fact]
    public void IncompleteAgentTailAndFileReplacementResumeFromWholeRecords()
    {
        var before = Now.AddHours(-2);
        var first = Row(before, before.AddMinutes(2), Now.AddDays(3)) + "\n";
        var second = Row(before.AddMinutes(3), before.AddMinutes(5), Now.AddDays(3)) + "\n";
        using var initial = new MemoryStream(Encoding.UTF8.GetBytes(first + second[..(second.Length / 2)]));
        var batch = CodexQuotaImporter.ReadAgentBatch(initial, null, 1, Now, CancellationToken.None);
        Assert.Equal(2, batch.Points.Length);
        Assert.Equal(Encoding.UTF8.GetByteCount(first), batch.Checkpoint.Offset);

        using var appended = new MemoryStream(Encoding.UTF8.GetBytes(first + second));
        var resumed = CodexQuotaImporter.ReadAgentBatch(appended, batch.Checkpoint, 2, Now, CancellationToken.None);
        Assert.Equal(2, resumed.Points.Length);
        Assert.Equal(before.AddMinutes(3), resumed.Points[0].Timestamp);
        Assert.Equal(appended.Length, resumed.Checkpoint.Offset);

        using var replaced = new MemoryStream(Encoding.UTF8.GetBytes(second));
        var replay = CodexQuotaImporter.ReadAgentBatch(replaced, resumed.Checkpoint, 3, Now, CancellationToken.None);
        Assert.Equal(2, replay.Points.Length);
        Assert.Equal(before.AddMinutes(3), replay.Points[0].Timestamp);
    }

    [Fact]
    public void DetectsNormalAndBankedEarlyResetsAndKeepsUnsourcedCauseUnknown()
    {
        var at = Now.AddHours(-1);
        var prior = Point(at, at.AddMinutes(2), 90, 2);
        var ordinary = Point(at.AddMinutes(4), at.AddMinutes(2).AddDays(7), 3, 2);
        var rollover = Assert.Single(CodexQuotaTransitions.Detect([prior, ordinary]));
        Assert.Equal(("reset", "ordinary", "scheduledRollover"), (rollover.Kind, rollover.ResetType, rollover.Evidence));

        prior = Point(at, at.AddDays(2), 90, 2);
        var early = Point(at.AddMinutes(4), at.AddMinutes(4).AddDays(7), 2, 1);
        var manual = Assert.Single(CodexQuotaTransitions.Detect([prior, early]));
        Assert.Equal(("reset", "manual", "earlyRolloverAndBankDecrease"), (manual.Kind, manual.ResetType, manual.Evidence));

        var anotherAccount = "account-another";
        var coincident = CodexQuotaTransitions.Detect([prior, early with { ResetCreditsAvailable = null },
            prior with { AccountScope = anotherAccount }, early with { AccountScope = anotherAccount, ResetCreditsAvailable = 2 }]);
        Assert.Equal(2, coincident.Length);
        Assert.All(coincident, transition => Assert.Equal("unknown", transition.ResetType));
        Assert.Empty(CodexQuotaTransitions.Detect([prior, early with { AccountScope = "localSignIn" }]));
    }

    [Fact]
    public void DistinguishesDurationAndAliasChangesAndUsesSourceMatchedStreams()
    {
        var at = Now.AddHours(-1);
        var primary = Point(at, at.AddHours(4), 35, 3) with { WindowMinutes = 300 };
        var secondary = Point(at, at.AddDays(5), 10, 3) with { WindowId = "codex/secondary" };
        var following = Point(at.AddMinutes(5), at.AddDays(5), 11, 3);
        var transitions = CodexQuotaTransitions.Detect([primary, secondary, following]);
        Assert.Equal(2, transitions.Length);
        Assert.All(transitions, row =>
        {
            Assert.Equal("periodChanged", row.Kind);
            Assert.Null(row.ResetType);
        });
        Assert.Contains(transitions, row => row.Evidence == "windowDurationChanged");
        Assert.Contains(transitions, row => row.Evidence == "windowIdentifierChanged");
        Assert.Empty(CodexQuotaTransitions.Detect([primary, following with { Source = "agentController" }]));

        var returned = secondary with { Timestamp = following.Timestamp.AddMinutes(2) };
        Assert.Equal(2, CodexQuotaTransitions.Detect([secondary, following, returned])
            .Count(row => row.Evidence == "windowIdentifierChanged"));
    }

    [Fact]
    public void DoesNotSplitPeriodsForResetClockJitterOrAUsageCorrection()
    {
        var at = Now.AddHours(-1);
        var prior = Point(at, at.AddDays(3), 80, 2);
        var after = prior with { Timestamp = at.AddMinutes(2), UsedPercent = 79, ResetsAt = prior.ResetsAt!.Value.AddSeconds(12) };
        Assert.True(CodexQuotaTransitions.SameSchedule(prior.ResetsAt, after.ResetsAt));
        Assert.Empty(CodexQuotaTransitions.Detect([prior, after]));
    }

    [Fact]
    public void LiveHistoryKeepsMaterialCreditChangesAndCompactsRepeatedSamples()
    {
        using var scratch = new Scratch();
        var store = scratch.NewStore();
        var begin = Now.AddHours(-3);
        var initial = Point(begin, Now.AddDays(6), 80, 3) with { Balance = 8 };
        store.Record([initial], Now);
        store.Record([initial with { Timestamp = begin.AddMinutes(2) }], Now);
        store.Record([initial with { Timestamp = begin.AddMinutes(4), Balance = 7 }], Now);
        store.Record([initial with { Timestamp = begin.AddMinutes(19), Balance = 7 }], Now);
        var selected = store.Read(begin, begin.AddHours(1)).Points;
        Assert.Equal(3, selected.Length);
        Assert.Equal(new decimal?[] { 8, 7, 7 }, selected.Select(row => row.Balance));
    }

    private static object Legacy(string source, DateTimeOffset at, DateTimeOffset? reset, decimal used) => new
    {
        Source = source,
        Point = new { Timestamp = at, WindowId = "codex/primary", UsedPercent = used },
        ResetsAt = reset,
    };

    private static string Row(DateTimeOffset before, DateTimeOffset after, DateTimeOffset reset) =>
        JsonSerializer.Serialize(new { before = Reading(before, reset, 40), after = Reading(after, reset, 41) });

    private static object Reading(DateTimeOffset at, DateTimeOffset reset, decimal used) => new
    {
        capturedAt = at,
        snapshot = new
        {
            accountId = "private-account-id",
            rateLimits = new
            {
                primary = new { usedPercent = used, windowDurationMins = 10080, resetsAt = reset.ToUnixTimeSeconds() },
                credits = new { hasCredits = true, unlimited = false, balance = "9.25" }
            },
            rateLimitResetCredits = new { availableCount = 3 },
        }
    };

    private static CodexQuotaPoint Point(DateTimeOffset at, DateTimeOffset reset, decimal use, int bank) =>
        new(at, "appServer", "account-fixture", "codex/primary", 10080, use, reset, null, null, bank, "provider");

    private sealed class Scratch : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("homeops-codex-quota-").FullName;

        internal CodexQuotaStore NewStore() => new(Options.Create(new CodexQuotaOptions()),
            Options.Create(new CodexAnalyticsOptions { DatabasePath = "usage.sqlite" }),
            new TestEnvironment { ContentRootPath = Path });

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
