using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexCapacityTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MultiBucketWindowsAreDynamicAndSingleBucketIsNotAddedAgain()
    {
        using var payload = JsonDocument.Parse("""
            {
              "rateLimits": {"limitId":"duplicate", "primary":{"usedPercent":31}},
              "rateLimitsByLimitId": {
                "codex":{"limitName":"Codex", "primary":{"usedPercent":30,"windowDurationMins":142,"resetsAt":1795773600},
                          "secondary":null, "another":{"usedPercent":44}},
                "extra":{"primary":{"usedPercent":101,"windowDurationMins":17}}
              },
              "rateLimitResetCredits":{"availableCount":2},
              "ordinaryUsageAllowed":true
            }
            """);
        var value = CodexCapacitySource.ParseSample(payload.RootElement, Now, "appServer")!;
        Assert.Equal(3, value.Windows.Count);
        Assert.DoesNotContain(value.Windows, x => x.Id.StartsWith("duplicate", StringComparison.Ordinal));
        var primary = Assert.Single(value.Windows, x => x.Id == "codex/primary");
        Assert.Equal("Codex", primary.Label);
        Assert.Equal(142, primary.WindowMinutes);
        Assert.Equal(70, primary.RemainingPercent);
        Assert.Equal(0, Assert.Single(value.Windows, x => x.Id == "extra/primary").RemainingPercent);
        Assert.Equal(2, value.ResetCreditsAvailable);
        Assert.True(value.OrdinaryUsageAllowed);
    }

    [Fact]
    public void FallbackUsesCaptureTimeAndRejectsPartialOrFutureRows()
    {
        const string line = """
            {"recordedAt":"2026-11-27T10:00:00Z",
              "before":{"capturedAt":"2026-11-27T09:50:00Z",
                        "snapshot":{"rateLimits":{"primary":{"usedPercent":23}}}},
              "after":{"capturedAt":"2026-11-27T11:00:00Z",
                       "snapshot":{"rateLimits":{"primary":{"usedPercent":99}}}}}
            """;
        var fallback = CodexCapacitySource.ParseFallbackLine(line, Now)!;
        Assert.Equal("agentController", fallback.Source);
        Assert.Equal(Now.AddMinutes(-10), fallback.CapturedAt);
        Assert.Equal(23, Assert.Single(fallback.Windows).UsedPercent);
        Assert.Null(CodexCapacitySource.ParseFallbackLine(line[..^2], Now));
    }

    [Fact]
    public void CapacityChangesRequireLiveBaselineAndResetEvidence()
    {
        var upcoming = Now.AddMinutes(10);
        var prior = new CodexCapacityWindow("codex/primary", "Codex", 78, 22, 240, upcoming, null);
        var high = prior with { UsedPercent = 96, RemainingPercent = 4 };

        Assert.Empty(CodexCapacitySource.ObservedChanges(null, [high], Now));
        var warning = Assert.Single(CodexCapacitySource.ObservedChanges([prior], [high], Now));
        Assert.Equal("capacityThreshold", warning.Type);
        Assert.Equal("transition", warning.Origin);
        Assert.Null(warning.SourceTime);
        Assert.Empty(CodexCapacitySource.ObservedChanges([high], [high], Now.AddMinutes(1)));

        var renewed = high with { UsedPercent = 1, RemainingPercent = 99, ResetsAt = upcoming.AddHours(4) };
        Assert.Empty(CodexCapacitySource.ObservedChanges([high], [renewed], Now));
        var reset = Assert.Single(CodexCapacitySource.ObservedChanges([high], [renewed], upcoming.AddMinutes(1)));
        Assert.Equal("capacityReset", reset.Type);
        Assert.Equal(upcoming.AddMinutes(1), reset.ObservedAt);
    }

    [Fact]
    public void CapacityHistoryPreservesResetIdentityAcrossPersistence()
    {
        var path = Path.GetTempFileName();
        try
        {
            var reset = Now.AddMinutes(10);
            var prior = new CodexCapacityWindow("codex/primary", "Codex", 80, 20, 240, reset, null);
            var current = prior with { UsedPercent = 2, RemainingPercent = 98, ResetsAt = reset.AddHours(4) };
            var history = new CodexCapacityHistory();
            history.Record(new("appServer", Now, [prior], null, null, true), Now);
            var later = Now.AddHours(1);
            history.Record(new("appServer", later, [current], null, null, true), later);
            history.Save(path);

            var restarted = new CodexCapacityHistory();
            restarted.Load(path, later);
            Assert.Equal(new DateTimeOffset?[] { reset, current.ResetsAt },
                restarted.Project("appServer", [current], later).Select(point => point.ResetsAt));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FallbackKeepsLastSuccessfulTimeAndDoesNotPublishTransitions()
    {
        var root = Path.Combine(Path.GetTempPath(), "homeops-capacity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string captured = "2026-11-27T09:48:00Z";
            await File.WriteAllLinesAsync(Path.Combine(root, "fallback.jsonl"), [
                """{"after":{"capturedAt":"2026-11-27T09:48:00Z","snapshot":{"rateLimits":{"primary":{"usedPercent":81}}}}}""",
                """{"after":"""
            ]);
            var options = new OperationsOptions
            {
                CodexCapacity = new CodexCapacityOptions { FallbackPath = "fallback.jsonl", HistoryPath = "history.json" }
            };
            var source = new CodexCapacitySource(Options.Create(options), new TestEnvironment(root), new NoAppServer(),
                new TestClock(), NullLogger<CodexCapacitySource>.Instance);
            var reading = await source.ReadAsync(CancellationToken.None);

            Assert.Equal(DateTimeOffset.Parse(captured), reading.ObservedAt);
            Assert.Equal(reading.ObservedAt, reading.SucceededAt);
            Assert.Empty(reading.Events!);
            var data = Assert.IsType<CodexCapacityData>(reading.Data);
            Assert.Equal("agentController", data.Source);
            Assert.Equal(81, Assert.Single(data.Windows).UsedPercent);
            Assert.Single(data.History);

            var restarted = new CodexCapacitySource(Options.Create(options), new TestEnvironment(root), new NoAppServer(),
                new TestClock(), NullLogger<CodexCapacitySource>.Instance);
            var reread = await restarted.ReadAsync(CancellationToken.None);
            Assert.Single(Assert.IsType<CodexCapacityData>(reread.Data).History);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class NoAppServer : ICodexAppServer
    {
        public Task<JsonElement?> ReadRateLimitsAsync(CancellationToken token) =>
            Task.FromException<JsonElement?>(new IOException("Test source unavailable"));
        public Task<JsonElement?> ReadAccountUsageAsync(CancellationToken token) =>
            Task.FromResult<JsonElement?>(null);
    }

    private sealed class TestClock : TimeProvider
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
}
