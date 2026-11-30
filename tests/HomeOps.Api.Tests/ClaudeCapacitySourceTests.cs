using System.Net;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ClaudeCapacitySourceTests
{
    [Fact]
    public async Task DefaultSourceIsDisabledAndDoesNotCreateHistoryOrContactClaude()
    {
        var clock = new TestClock();
        var client = new FakeClient(_ => throw new InvalidOperationException());
        var options = new ClaudeCapacityOptions();
        var source = Create(options, client, clock);
        using var collector = Collector(source, clock);

        var reading = await source.ReadAsync(default);

        Assert.True(reading.NotConfigured);
        Assert.Equal(0, client.Calls);
        Assert.Equal(900, options.IntervalSeconds);
        Assert.Equal(30, options.RetentionDays);
        Assert.Equal("disabled", collector.ClaudeCapacitySnapshot()!.Source.Status);
    }

    [Fact]
    public async Task CapacityHasPrivateCacheAndDoesNotEnterGeneralSnapshots()
    {
        var clock = new TestClock();
        var client = new FakeClient(_ => Task.FromResult(Reading(clock.Now)));
        var source = Create(EnabledOptions(), client, clock);
        using var collector = Collector(source, clock);
        await collector.RefreshAsync(source, default);

        var snapshot = collector.ClaudeCapacitySnapshot()!;

        Assert.Equal("ready", snapshot.Source.Status);
        var data = Assert.IsType<ClaudeCapacityData>(snapshot.Source.Data);
        Assert.Equal(37m, Assert.Single(data.Windows).RemainingPercent);
        Assert.Equal("EUR", data.ExtraUsage!.Currency);
        Assert.Equal(clock.Now, snapshot.Source.LastObservationAt);
        Assert.Equal("liveScopedArray", data.FreshnessEvidence);
        Assert.DoesNotContain(ClaudeCapacitySource.SourceKey, collector.Snapshot().Sources.Keys);
        Assert.DoesNotContain(ClaudeCapacitySource.SourceKey, collector.OverviewSnapshot().Sources.Keys);
        Assert.Empty(collector.OverviewSnapshot().Activity);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task BackoffKeepsLastGoodAndUnexpectedActivityHaltsSubsequentReads()
    {
        var clock = new TestClock();
        var client = new FakeClient(_ => Task.FromResult(Reading(clock.Now)));
        var source = Create(EnabledOptions(), client, clock);
        using var collector = Collector(source, clock);
        await collector.RefreshAsync(source, default);
        var first = clock.Now;

        clock.Now = first.AddMinutes(15);
        client.Read = _ => throw new ClaudeCapacityException("throttled");
        await collector.RefreshAsync(source, default);
        var deferred = collector.ClaudeCapacitySnapshot()!;
        Assert.Equal("offline", deferred.Source.Status);
        Assert.Equal(first, deferred.Source.LastObservationAt);
        Assert.Equal(clock.Now.AddMinutes(15), deferred.Diagnostics.RetryAt);
        Assert.Equal("throttled", deferred.Diagnostics.Reason);
        await collector.RefreshAsync(source, default);
        Assert.Equal(2, client.Calls);

        clock.Now = first.AddMinutes(30);
        await collector.RefreshAsync(source, default);
        Assert.Equal(first.AddMinutes(60), collector.ClaudeCapacitySnapshot()!.Diagnostics.RetryAt);

        clock.Now = first.AddMinutes(60);
        client.Read = _ => throw new ClaudeCapacityException("unexpectedActivity", haltUntilRestart: true);
        await collector.RefreshAsync(source, default);
        clock.Now = first.AddDays(2);
        await collector.RefreshAsync(source, default);

        var halted = collector.ClaudeCapacitySnapshot()!;
        Assert.True(halted.Diagnostics.Halted);
        Assert.Null(halted.Diagnostics.RetryAt);
        Assert.Equal("stale", halted.Source.Freshness);
        Assert.Equal(first, halted.Source.LastObservationAt);
        Assert.Equal(4, client.Calls);
    }

    [Fact]
    public async Task OverlappingReadsDoNotStartAnotherClient()
    {
        var clock = new TestClock();
        var pending = new TaskCompletionSource<ClaudeCapacitySample>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeClient(token => pending.Task.WaitAsync(token));
        var source = Create(EnabledOptions(), client, clock);

        var first = source.ReadAsync(default);
        await Assert.ThrowsAsync<OperationsDeferredException>(() => source.ReadAsync(default));
        pending.SetResult(Reading(clock.Now));
        await first;

        Assert.Equal(1, client.Calls);
    }

    [Theory]
    [InlineData("127.0.0.1", "localhost:54110", null, true)]
    [InlineData("::1", "[::1]:54110", null, true)]
    [InlineData("192.0.2.10", "localhost:54110", null, false)]
    [InlineData("127.0.0.1", "example.invalid", null, false)]
    [InlineData("127.0.0.1", "localhost:54110", "X-Forwarded-For", false)]
    [InlineData("127.0.0.1", "localhost:54110", "Forwarded", false)]
    public void EndpointRequiresDirectLocalRequest(string address, string host, string? forwardingHeader, bool expected)
    {
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Parse(address);
        request.Request.Host = new HostString(host);
        if (forwardingHeader is not null)
            request.Request.Headers[forwardingHeader] = "synthetic";

        Assert.Equal(expected, OperationsCenterExtensions.IsDirectLocalRequest(request));
    }

    private static ClaudeCapacityOptions EnabledOptions() => new() { Enabled = true, HistoryPath = "" };

    private static ClaudeCapacitySource Create(ClaudeCapacityOptions options, FakeClient client, TestClock clock) =>
        new(Options.Create(new OperationsOptions { ClaudeCapacity = options }), new TestEnvironment(), client, clock);

    private static OperationsCollector Collector(ClaudeCapacitySource source, TestClock clock) =>
        new([source], clock, NullLogger<OperationsCollector>.Instance);

    private static ClaudeCapacitySample Reading(DateTimeOffset at) => new(at,
        [new("five_hour", "Five-hour", 63m, 37m, 300, at.AddHours(2), "active")],
        new(true, 180, 1500, 12m, "EUR"));

    private sealed class FakeClient(Func<CancellationToken, Task<ClaudeCapacitySample>> read) : IClaudeCapacityClient
    {
        public int Calls { get; private set; }
        public Func<CancellationToken, Task<ClaudeCapacitySample>> Read { get; set; } = read;

        public Task<ClaudeCapacitySample> ReadAsync(CancellationToken token)
        {
            Calls++;
            return Read(token);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 12, 14, 30, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "HomeOps.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
