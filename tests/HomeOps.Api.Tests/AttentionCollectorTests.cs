using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AttentionCollectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "homeops-collector-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new();
    private readonly ServiceSource _source = new();

    private OperationsCollector Open()
    {
        var activity = new OperationsActivity("activity.json", _root, NullLogger<OperationsActivity>.Instance);
        var engine = new AttentionEngine(Path.Combine(_root, "attention.json"), 90, NullLogger<AttentionEngine>.Instance);
        return new([_source], _clock, NullLogger<OperationsCollector>.Instance, activity, engine);
    }

    [Fact]
    public async Task CollectionConfirmsWithoutClientsAndEveryReaderSeesTheSameEpisode()
    {
        _source.Set(_clock.Now, running: false);
        using (var first = Open())
        {
            // The background collector has published its first batch when it schedules its next poll.
            await first.StartAsync(CancellationToken.None);
            await _clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await first.StopAsync(CancellationToken.None);
            _clock.Advance();
            await first.RefreshAsync(_source, CancellationToken.None); // same producer timestamp
            Assert.Empty(first.OverviewSnapshot().Attention!.Issues);
            _clock.Advance();
            _source.Set(_clock.Now, running: false, "serviceStopped");
            await first.RefreshAsync(_source, CancellationToken.None);
            Assert.Single(first.Snapshot().Activity, item => item.Type == "serviceStopped");
            Assert.Contains(first.OverviewSnapshot().Activity, item => item.Type == "serviceStopped");
            Assert.DoesNotContain(first.OverviewSnapshot().Attention!.Activity, item => item.Type == "serviceStopped");
        }

        using var restarted = Open();
        var readers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(restarted.OverviewSnapshot)));
        var issue = Assert.Single(readers[0].Attention!.Issues);
        Assert.Equal(Clock.Start, issue.FirstObservedAt);
        Assert.All(readers, snapshot =>
        {
            Assert.Equal(1, snapshot.Attention!.Total);
            Assert.Equal(issue.EpisodeId, Assert.Single(snapshot.Attention.Issues).EpisodeId);
            Assert.Equal(issue.EpisodeId, Assert.Single(snapshot.Attention.Transitions).EpisodeId);
        });
        Assert.Equal(3, _source.Reads);

        foreach (var transition in new[] { (string?)null, "serviceRecovered" })
        {
            _clock.Advance();
            _source.Set(_clock.Now, running: true, transition);
            await restarted.RefreshAsync(_source, CancellationToken.None);
        }
        var recovered = restarted.OverviewSnapshot();
        Assert.Empty(recovered.Attention!.Issues);
        Assert.True(recovered.Attention.Complete);
        Assert.Equal(new[] { "attentionRecovered", "attentionActivated" }, recovered.Attention.Transitions.Select(x => x.Type));
        Assert.Equal(2, recovered.Attention.Activity.Count);
        Assert.Equal(2, recovered.Activity.Count);
        Assert.All(recovered.Attention.Transitions, item => Assert.Equal(issue.EpisodeId, item.EpisodeId));
    }

    [Fact]
    public void OverviewUsesExplicitManifestSelectionForIssuesAndEvents()
    {
        var manifest = OverviewSelection.Default;
        Assert.True(manifest.IncludesRule("gitConflict"));
        Assert.False(manifest.IncludesRule("worktreeConflict"));
        Assert.False(manifest.IncludesRule("all"));
        Assert.False(manifest.Includes(new OperationsEvent("oddmint-business:quant-demo", "oddmintBusiness",
            "Operations", "boardDecision", null, Clock.Start, "info", "Example", "event")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        public static DateTimeOffset Start { get; } = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Now { get; private set; } = Start;
        public TaskCompletionSource DelayScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance() => Now = Now.AddSeconds(10);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            DelayScheduled.TrySetResult();
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private sealed class ServiceSource : IOperationsSource
    {
        public string Key => "services";
        public OperationsSourceOptions Options { get; } = new();
        public int Reads { get; private set; }
        private OperationsReading _reading = new(null, null);

        public void Set(DateTimeOffset marker, bool running, string? transition = null)
        {
            var service = new BqServiceStatus("test", "running", "configuration", running, "managed",
                running ? "ready" : "unknown", running, null, null, null, 0, null);
            var events = transition == null ? null : new[] { new OperationsEvent("bq:test:" + transition,
                "services", "test", transition, null, marker, "warning", "Service state", "transition") };
            _reading = new(new BqServicesData([service], [], "complete", "complete"), marker, Events: events);
        }

        public Task<OperationsReading> ReadAsync(CancellationToken token)
        {
            Reads++;
            return Task.FromResult(_reading);
        }
    }
}
