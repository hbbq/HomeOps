using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OperationsCollectorTests
{
    [Fact]
    public async Task PublishedSnapshotSeparatesObservationRetrievalAndChange()
    {
        var clock = new TestClock();
        var source = new TestSource("test", _ => Read(12, clock.GetUtcNow().AddMinutes(-5), "12"));
        using var collector = Create(clock, source);

        Assert.Equal("unknown", collector.Snapshot().Sources["test"].Status);
        await collector.RefreshAsync(source, CancellationToken.None);

        var initial = collector.Snapshot().Sources["test"];
        Assert.Equal("ready", initial.Status);
        Assert.Equal("online", initial.Availability);
        Assert.Equal(initial.LastSuccessAt, clock.GetUtcNow());
        Assert.Equal(initial.LastObservationAt, clock.GetUtcNow().AddMinutes(-5));
        Assert.Null(initial.LastChangeAt);

        clock.Advance(TimeSpan.FromMinutes(1));
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Null(collector.Snapshot().Sources["test"].LastChangeAt);

        source.Read = _ => Read(13, clock.GetUtcNow(), "13");
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Equal(clock.GetUtcNow(), collector.Snapshot().Sources["test"].LastChangeAt);
    }

    [Fact]
    public async Task IncompleteDataShowsUnknownWithSuccessfulRetrieval()
    {
        var clock = new TestClock();
        var source = new TestSource("test", _ => Read(null, null));
        using var collector = Create(clock, source);
        await collector.RefreshAsync(source, CancellationToken.None);

        var state = collector.Snapshot().Sources["test"];
        Assert.Equal("unknown", state.Status);
        Assert.Equal("online", state.Availability);
        Assert.Equal("unknown", state.Freshness);
        Assert.NotNull(state.LastSuccessAt);
        Assert.Null(state.Data);
    }

    [Fact]
    public async Task OldSnapshotAgesIndependentlyOfSuccessfulFileReads()
    {
        var clock = new TestClock();
        var observedAt = clock.GetUtcNow();
        var source = new TestSource("test", _ => Read(1, observedAt));
        using var collector = Create(clock, source);
        await collector.RefreshAsync(source, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(16));
        await collector.RefreshAsync(source, CancellationToken.None);

        var stale = collector.Snapshot().Sources["test"];
        Assert.Equal("stale", stale.Status);
        Assert.Equal("online", stale.Availability);
        Assert.Equal("stale", stale.Freshness);
        Assert.Equal(observedAt, stale.LastObservationAt);
        Assert.Equal(clock.GetUtcNow(), stale.LastSuccessAt);
        Assert.Equal(1, stale.Data);
    }

    [Fact]
    public async Task FaultKeepsLastGoodAndRecoveryReplacesIt()
    {
        var clock = new TestClock();
        var source = new TestSource("test", _ => Read(1, clock.GetUtcNow(), "1"));
        using var collector = Create(clock, source);
        var observedAt = clock.GetUtcNow();
        await collector.RefreshAsync(source, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(20));
        source.Read = _ => throw new InvalidDataException("Invalid JSON");
        await collector.RefreshAsync(source, CancellationToken.None);
        var offline = collector.Snapshot().Sources["test"];
        Assert.Equal("offline", offline.Status);
        Assert.Equal("stale", offline.Freshness);
        Assert.Equal(observedAt, offline.LastSuccessAt);
        Assert.Equal(observedAt, offline.LastObservationAt);
        Assert.Equal(clock.GetUtcNow(), offline.LastAttemptAt);
        Assert.Equal(1, offline.Data);

        source.Read = _ => Read(2, clock.GetUtcNow(), "2");
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Equal("ready", collector.Snapshot().Sources["test"].Status);
        Assert.Equal(2, collector.Snapshot().Sources["test"].Data);
    }

    [Fact]
    public async Task UpstreamFallbackKeepsProviderRetrievalTime()
    {
        var clock = new TestClock();
        var retrievedAt = clock.GetUtcNow().AddMinutes(-17);
        var issuedAt = retrievedAt.AddMinutes(-10);
        var source = new TestSource("test", _ =>
            Task.FromResult(new OperationsReading(2, issuedAt, IsStale: true, SucceededAt: retrievedAt)));
        using var collector = Create(clock, source);
        await collector.RefreshAsync(source, CancellationToken.None);

        var fallback = collector.Snapshot().Sources["test"];
        Assert.Equal("offline", fallback.Availability);
        Assert.Equal("stale", fallback.Freshness);
        Assert.Equal(retrievedAt, fallback.LastSuccessAt);
        Assert.Equal(issuedAt, fallback.LastObservationAt);
    }

    [Fact]
    public async Task BothOverviewProfilesReadOneExistingCacheEntryWithoutUpstreamCalls()
    {
        var clock = new TestClock();
        var reads = 0;
        var source = new TestSource("test", _ =>
        {
            Interlocked.Increment(ref reads);
            return Read(42, clock.GetUtcNow());
        });
        using var collector = Create(clock, source);
        await collector.RefreshAsync(source, CancellationToken.None);

        var observations = await Task.WhenAll(
            Task.Run(collector.OverviewSnapshot), Task.Run(collector.OverviewSnapshot), Task.Run(collector.Snapshot));

        Assert.All(observations, snapshot => Assert.Equal(42, snapshot.Sources["test"].Data));
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task BlockedSourceDoesNotDelayAnotherSourceOrSnapshot()
    {
        var clock = new TestClock();
        var pending = new TaskCompletionSource<OperationsReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TestSource("slow", token => pending.Task.WaitAsync(token));
        var fast = new TestSource("fast", _ => Read(7, clock.GetUtcNow()));
        using var collector = Create(clock, slow, fast);

        var slowRefresh = collector.RefreshAsync(slow, CancellationToken.None);
        await collector.RefreshAsync(fast, CancellationToken.None);
        var snapshot = collector.Snapshot();
        Assert.Equal("unknown", snapshot.Sources["slow"].Status);
        Assert.Equal("ready", snapshot.Sources["fast"].Status);

        pending.SetResult(new OperationsReading(9, clock.GetUtcNow()));
        await slowRefresh;
        Assert.Equal(9, collector.Snapshot().Sources["slow"].Data);
    }

    [Fact]
    public async Task MissingSecretPublishesNotConfiguredWithoutAnAttemptOrFailureEvent()
    {
        var clock = new TestClock();
        var source = new TestSource("openAiUsage", _ => Read(17, clock.GetUtcNow()));
        using var collector = Create(clock, source);
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Equal("ready", collector.Snapshot().Sources["openAiUsage"].Status);

        source.Read = _ => Task.FromResult(new OperationsReading(null, null, NotConfigured: true));
        clock.Advance(TimeSpan.FromMinutes(31));
        await collector.RefreshAsync(source, CancellationToken.None);
        await collector.RefreshAsync(source, CancellationToken.None);

        var snapshot = collector.Snapshot();
        var entry = snapshot.Sources["openAiUsage"];
        Assert.Equal("notConfigured", entry.Status);
        Assert.Equal("unknown", entry.Availability);
        Assert.Null(entry.Data);
        Assert.Null(entry.LastAttemptAt);
        Assert.Null(entry.LastSuccessAt);
        Assert.Empty(snapshot.Activity);
    }

    private static Task<OperationsReading> Read(object? data, DateTimeOffset? observedAt, string? key = null) =>
        Task.FromResult(new OperationsReading(data, observedAt, key));

    private static OperationsCollector Create(TestClock clock, params TestSource[] sources) =>
        new(sources, clock, NullLogger<OperationsCollector>.Instance);

    private sealed class TestSource(string key, Func<CancellationToken, Task<OperationsReading>> read) : IOperationsSource
    {
        public string Key { get; } = key;
        public OperationsSourceOptions Options { get; } = new() { StaleAfterSeconds = 900 };
        public Func<CancellationToken, Task<OperationsReading>> Read { get; set; } = read;

        public Task<OperationsReading> ReadAsync(CancellationToken cancellationToken) => Read(cancellationToken);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 26, 17, 45, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
