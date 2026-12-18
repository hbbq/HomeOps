using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomeOps.Api.History.Baselines;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class WakaBaselineReaderTests
{
    private const string OAuth = "waka_tok_test";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 18);

    [Fact]
    public async Task ClipsAndUnionsIntervalsWithoutTreatingUnfetchedDatesAsZero()
    {
        var start = Now.AddHours(-1);
        using var wire = new DurationsTransport(date => date == Today
            ? Durations(date, new
            {
                time = start.AddSeconds(-5).ToUnixTimeSeconds() + 0.125m,
                duration = 10.5m,
                project = "private-project"
            }, new
            {
                time = start.AddSeconds(3).ToUnixTimeSeconds(),
                duration = 12.375m
            }, new
            {
                time = Now.AddSeconds(-2).ToUnixTimeSeconds(),
                duration = 15
            })
            : Durations(date));
        using var reader = Reader(wire, new TestClock(Now));

        var snapshot = await reader.LoadAsync(Now, Now, default);

        Assert.Equal(Now, snapshot.Watermark);
        Assert.Equal(new UsageWindow(17_375, 0), snapshot.Read(start, Now));
        Assert.Equal(new UsageWindow(0, 0), snapshot.Read(start.AddDays(-1), Now.AddDays(-1)));
        Assert.Equal("wakaCoverageUnavailable", snapshot.Read(start.AddDays(-84), Now.AddDays(-84)).Exclusion);
        Assert.DoesNotContain("private-project", snapshot.Revision);
        Assert.Equal(8, wire.Requests.Count);
    }

    [Fact]
    public async Task UsesCachedWatermarkAndRefreshesInProgressDate()
    {
        var clock = new TestClock(Now);
        using var wire = new DurationsTransport(date => Durations(date));
        using var reader = Reader(wire, clock);
        await reader.LoadAsync(Now, Now, default);

        clock.Now = Now.AddMinutes(5);
        var cached = await reader.LoadAsync(clock.Now, clock.Now, default);
        Assert.Equal(Now, cached.Watermark);
        Assert.Single(wire.Requests.Where(date => date == Today));
        Assert.Single(wire.Requests.Where(date => date == Today.AddDays(-1)));

        clock.Now = Now.AddMinutes(11);
        var refreshed = await reader.LoadAsync(clock.Now, clock.Now, default);
        Assert.Equal(clock.Now, refreshed.Watermark);
        Assert.Equal(2, wire.Requests.Count(date => date == Today));
        Assert.Single(wire.Requests.Where(date => date == Today.AddDays(-1)));
    }

    [Fact]
    public async Task ReplayDoesNotUseLaterIntervalsInValueOrRevision()
    {
        var cutoff = Now.AddMinutes(-20);
        var activity = new { time = cutoff.AddSeconds(-5).ToUnixTimeSeconds(), duration = 10 };
        var laterActivity = new { time = cutoff.AddSeconds(15).ToUnixTimeSeconds(), duration = 10 };
        using var firstWire = new DurationsTransport(date => date == Today
            ? Durations(date, activity) : Durations(date));
        using var revisedWire = new DurationsTransport(date => date == Today
            ? Durations(date, activity, laterActivity) : Durations(date));
        using var first = Reader(firstWire, new TestClock(Now));
        using var revised = Reader(revisedWire, new TestClock(Now));

        var initial = await first.LoadAsync(cutoff, Now, default);
        var replay = await revised.LoadAsync(cutoff, Now, default);

        Assert.Equal(cutoff, replay.Watermark);
        Assert.Equal(new UsageWindow(5_000, 0), replay.Read(cutoff.AddHours(-1), cutoff));
        Assert.Equal(initial.Revision, replay.Revision);
    }

    [Theory]
    [InlineData(2026, 3, 29, 23)]
    [InlineData(2026, 10, 25, 25)]
    public async Task CrossesStockholmTransitionsUsingElapsedTime(int year, int month, int day, int hours)
    {
        var transition = new DateOnly(year, month, day);
        var start = Midnight(transition);
        var end = Midnight(transition.AddDays(1));
        var asOf = end.AddMinutes(30);
        using var wire = new DurationsTransport(date => Durations(date, new
        {
            time = Midnight(date).ToUnixTimeSeconds(),
            duration = 25 * 60 * 60
        }));
        using var reader = Reader(wire, new TestClock(asOf));

        var snapshot = await reader.LoadAsync(asOf, asOf, default);

        Assert.Equal(asOf, snapshot.Watermark);
        Assert.Equal(new UsageWindow(hours * 3_600_000L, 0), snapshot.Read(start, end));
        Assert.Equal(new UsageWindow(3_600_000, 0), snapshot.Read(end.AddMinutes(-30), asOf));
    }

    [Fact]
    public async Task RateLimitStopsNewBatchesAndHonorsRetryAfter()
    {
        var clock = new TestClock(Now);
        using var wire = new DurationsTransport(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) }
        });
        using var reader = Reader(wire, clock);

        var result = await reader.LoadAsync(clock.Now, clock.Now, default);
        Assert.Null(result.Watermark);
        Assert.Contains("wakaRetryDeferred", result.Reasons);
        Assert.Equal(3, wire.Requests.Count);

        clock.Now = Now.AddMinutes(1);
        await reader.LoadAsync(clock.Now, clock.Now, default);
        Assert.Equal(3, wire.Requests.Count);

        clock.Now = Now.AddMinutes(2);
        await reader.LoadAsync(clock.Now, clock.Now, default);
        Assert.Equal(6, wire.Requests.Count);
    }

    [Fact]
    public async Task InvalidCoverageAndPluginCredentialsCannotProduceObservations()
    {
        var clock = new TestClock(Now);
        using var wire = new DurationsTransport(date => Durations(date.AddDays(1)));
        using var reader = Reader(wire, clock);
        var invalid = await reader.LoadAsync(Now, Now, default);
        Assert.Null(invalid.Watermark);
        Assert.Equal("wakaCoverageUnavailable", invalid.Read(Now.AddHours(-1), Now).Exclusion);

        using var noRequests = new DurationsTransport(_ => throw new InvalidOperationException("Unexpected request"));
        using var plugin = Reader(noRequests, clock, "waka_plugin_test");
        var rejected = await plugin.LoadAsync(Now, Now, default);
        Assert.Null(rejected.Watermark);
        Assert.Contains("wakaNotConfigured", rejected.Reasons);
        Assert.Empty(noRequests.Requests);
    }

    private static WakaBaselineReader Reader(DurationsTransport wire, TimeProvider clock, string token = OAuth)
    {
        var settings = new OperationsOptions();
        settings.WakaTime.OAuthAccessToken = token;
        return new WakaBaselineReader(Options.Create(settings), wire, clock);
    }

    private static DateTimeOffset Midnight(DateOnly day) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), Stockholm.Zone));

    private static HttpResponseMessage Durations(DateOnly date, params object[] data) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                start = Midnight(date),
                end = Midnight(date.AddDays(1)).AddSeconds(-1),
                timezone = "Europe/Stockholm",
                data
            }))
        };

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class DurationsTransport(Func<DateOnly, HttpResponseMessage> reply)
        : HttpMessageHandler, IHttpClientFactory
    {
        internal ConcurrentBag<DateOnly> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal("OperationsWakaTime", name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(new AuthenticationHeaderValue("Bearer", OAuth), request.Headers.Authorization);
            Assert.Equal("/api/v1/users/current/durations", request.RequestUri!.AbsolutePath);
            var query = request.RequestUri.Query;
            Assert.EndsWith("&timezone=Europe%2FStockholm", query);
            var date = DateOnly.ParseExact(query.Substring("?date=".Length, 10), "yyyy-MM-dd",
                CultureInfo.InvariantCulture);
            Requests.Add(date);
            return Task.FromResult(reply(date));
        }
    }
}
