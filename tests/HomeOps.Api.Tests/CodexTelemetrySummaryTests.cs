using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexTelemetrySummaryTests
{
    [Fact]
    public async Task PollsCachedReadingsAndUsesTheLatestResetDeadline()
    {
        var clock = new TestClock { Now = DateTimeOffset.Parse("2026-12-07T22:59:50Z") };
        var window = new CodexCapacityWindow("codex/secondary", "Codex", 25, 75,
            CodexCapacityData.WeeklyMinutes, clock.Now.AddSeconds(3), 3);
        var capacity = new Source("codexCapacity") { Reading = Capacity(window, clock.Now) };
        var daily = new Source("codexActivity")
        {
            Reading = new(CodexActivityProjection.Build([], clock.Now, true, null) with
            {
                TodayTokens = 3_000_000_000L, TodaySessions = 5, TodayMainSessions = 3
            }, clock.Now)
        };
        var live = new CodexDeveloperSummary(2, 4, null, "partial", clock.Now, clock.Now.AddSeconds(18));
        using var collector = new OperationsCollector([capacity, daily], clock,
            NullLogger<OperationsCollector>.Instance, codexMonitor: new LiveSource(live));

        Assert.Equal(new CodexTelemetrySummary(ActiveSessions: 2, ActiveSubagents: 4), collector.CodexSummary());
        await collector.RefreshAsync(capacity, default);
        await collector.RefreshAsync(daily, default);
        Assert.Equal(new CodexTelemetrySummary(75, 3, 2, 4, null, null, 1, 3_000_000_000L, 3),
            collector.CodexSummary());

        clock.Now = clock.Now.AddSeconds(4);
        Assert.Equal(0, collector.CodexSummary().WeeklyResetSeconds);
        Assert.Equal(1, capacity.Reads);
        Assert.Equal(1, daily.Reads);
        capacity.Reading = Capacity(window with { ResetsAt = clock.Now.AddDays(7) }, clock.Now);
        await collector.RefreshAsync(capacity, default);
        Assert.Equal(604_800, collector.CodexSummary().WeeklyResetSeconds);

        clock.Now = clock.Now.AddSeconds(6); // Midnight in Stockholm.
        Assert.Equal(new CodexTelemetrySummary(75, 604_794, BankedResetsRemaining: 1), collector.CodexSummary());
    }

    private static OperationsReading Capacity(CodexCapacityWindow window, DateTimeOffset observed) =>
        new(new CodexCapacityData("appServer", [window], [], null, 1, null), observed);

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class LiveSource(CodexDeveloperSummary summary) : ICodexDeveloperSummarySource
    {
        public CodexDeveloperSummary ReadDeveloperSummary(DateTimeOffset now) => summary.At(now);
    }

    private sealed class Source(string key) : IOperationsSource
    {
        internal OperationsReading Reading { get; set; } = new(null, null);
        internal int Reads { get; private set; }
        public string Key => key;
        public OperationsSourceOptions Options { get; } = new();

        public Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Reading);
        }
    }
}
