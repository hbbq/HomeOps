using System.Net;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Acquisition;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class SmartThingsMotionMonitorTests
{
    private const string Device = "d066aa3e-24c8-471f-ae48-9be1004e99fb";
    private const string PointKey = "main/motionSensor/motion";
    private const string Location = "bb622c5f-2093-4091-8352-442c1cbd2e92";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 19, 26, 15, TimeSpan.Zero);

    [Fact]
    public async Task RawMotionArrivesBeforeHistoryAndCrossSourceDuplicateDoesNotRetrigger()
    {
        var monitor = Monitor();
        var rawAt = Now.AddMilliseconds(-5_767);
        var historyAt = rawAt.AddMilliseconds(41);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(token => response.Task.WaitAsync(token));

        var pending = Poll(monitor, client, Now, rawAt, active: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await monitor.WaitForChangeAsync(timeout.Token);
        Assert.Equal("checking", monitor.Snapshot().Status);
        Assert.Equal(rawAt, monitor.Snapshot().LastMotionAt);
        Assert.Equal(Now, monitor.Snapshot().LastMotionReceivedAt);

        response.SetResult(Response(new { items = new[] { Row(historyAt, "active") } }));
        await pending;
        Assert.Equal("fresh", monitor.Snapshot().Status);
        Assert.Equal(rawAt, monitor.Snapshot().LastMotionAt);
        using var duplicate = Client(_ => Task.FromResult(Response(new { items = new[] { Row(historyAt, "active") } })));
        await Poll(monitor, duplicate, Now.AddSeconds(35), rawAt, active: true);
        Assert.Equal(Now.AddSeconds(35), monitor.Snapshot().ConfirmedAt);
        Assert.Equal(rawAt, monitor.Snapshot().LastMotionAt);
        Assert.Equal(Now, monitor.Snapshot().LastMotionReceivedAt);
    }

    [Fact]
    public async Task DistinctHistoryMotionRetriggersWithRawInactiveAndFiltersOtherDevices()
    {
        var monitor = Monitor();
        var latestActive = Now.AddSeconds(-5);
        var inactive = latestActive.AddMilliseconds(200);
        using var client = Client(_ => Task.FromResult(Response(new { items = new[]
        {
            Row(Now.AddSeconds(-1), "active", "00000000-0000-0000-0000-000000000001"),
            Row(inactive, "inactive"),
            Row(latestActive, "active"),
            Row(latestActive.AddSeconds(-19), "active")
        } })));

        await Poll(monitor, client, Now, inactive, active: false);

        var snapshot = monitor.Snapshot();
        Assert.Equal("fresh", snapshot.Status);
        Assert.False(snapshot.Active);
        Assert.Equal(latestActive, snapshot.LastMotionAt);
        Assert.Equal(Now, snapshot.LastMotionReceivedAt);
    }

    [Fact]
    public async Task NearestHistoryTimestampPairedOnceAndDistinctNearbyHistoryEventRetained()
    {
        var monitor = Monitor();
        var raw = Now.AddSeconds(-1);
        var newHistory = raw.AddMilliseconds(88);
        using var client = Client(_ => Task.FromResult(Response(new { items = new[]
        {
            Row(newHistory, "active"), Row(raw.AddMilliseconds(41), "active")
        } })));

        await Poll(monitor, client, Now, raw, active: true);
        Assert.Equal(newHistory, monitor.Snapshot().LastMotionAt);
    }

    [Fact]
    public async Task RecentActiveHistoryAheadOfRawInactiveCannotAuthorizeOff()
    {
        var monitor = Monitor();
        var recent = Now.AddSeconds(-2);
        var inactive = recent.AddMilliseconds(-200);
        using var client = Client(_ => Task.FromResult(Response(new
        {
            items = new[] { Row(recent, "active"), Row(inactive, "inactive") }
        })));

        await Poll(monitor, client, Now, inactive, active: false);
        var snapshot = monitor.Snapshot();
        Assert.Equal(recent, snapshot.LastMotionAt);
        Assert.Equal("history-unavailable", snapshot.Status);
        Assert.Equal("history-ahead-of-inactive-status", snapshot.Reason);
    }

    [Fact]
    public async Task HistoryUnavailableNeverDiscardsKnownPositiveOrCertifiesAbsence()
    {
        var monitor = Monitor();
        var seen = Now.AddSeconds(-2);
        using var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)));

        await Poll(monitor, client, Now, seen, active: true);
        Assert.Equal(seen, monitor.Snapshot().LastMotionAt);
        Assert.Equal("motion-history-authorization", monitor.Snapshot().Reason);
        await Poll(monitor, client, Now.AddSeconds(30), Now, active: false);
        Assert.Equal("history-unavailable", monitor.Snapshot().Status);
        Assert.Equal(seen, monitor.Snapshot().LastMotionAt);
        monitor.ReportMissing("missing");
        Assert.Equal("missing", monitor.Snapshot().Status);
        Assert.Null(monitor.Snapshot().Active);
        Assert.Equal(seen, monitor.Snapshot().LastMotionAt);
    }

    [Fact]
    public async Task DoesNotInventMotionTimeForAnUntimestampedOrFutureActiveState()
    {
        var monitor = Monitor();
        using var client = Client(_ => Task.FromResult(Response(new { items = Array.Empty<object>() })));

        await Poll(monitor, client, Now, null, active: true);
        Assert.Null(monitor.Snapshot().LastMotionAt);
        Assert.Equal("motion-timestamp-unavailable", monitor.Snapshot().Reason);
        await Poll(monitor, client, Now.AddSeconds(1), Now.AddMinutes(1), active: true);
        Assert.Null(monitor.Snapshot().LastMotionAt);
    }

    [Fact]
    public async Task TruncatedHistoryRequiresTheObservedPageToCoverDeadlineWindow()
    {
        var monitor = Monitor();
        var seen = Now.AddSeconds(-2);
        var requests = 0;
        using var client = Client(_ =>
        {
            requests++;
            return Task.FromResult(Response(new
            {
                items = new[] { Row(seen, "active") },
                _links = new { next = new { href = "https://not-smartthings.example/history/devices" } }
            }));
        });

        await Poll(monitor, client, Now, seen, active: true);
        Assert.Equal(1, requests);
        Assert.Equal("history-unavailable", monitor.Snapshot().Status);
        Assert.Equal("motion-history-coverage-incomplete", monitor.Snapshot().Reason);
        Assert.Equal(seen, monitor.Snapshot().LastMotionAt);
    }

    [Fact]
    public void CompleteWindowUsesEpochRatherThanWholeSecondDisplayTime()
    {
        var older = Now.AddMinutes(-60);
        var latest = Now.AddMilliseconds(-123);
        var page = JsonSerializer.SerializeToElement(new
        {
            items = new[] { Row(latest, "active"), Row(older, "inactive") },
            _links = new { next = new { href = "/history/devices?cursor=more" } }
        });

        var result = SmartThingsMotionHistory.Parse(page, Device, PointKey, Now.AddMinutes(-30), Now);
        Assert.True(result.Complete);
        Assert.Equal(latest, result.LastActiveAt);
    }

    [Fact]
    public async Task SourcePublishesRawTargetWhileOtherDevicesAndHistoryAreStillReading()
    {
        const string other = "00000000-0000-0000-0000-000000000001";
        var eventAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds());
        var otherResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var historyResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new SourceHandler((path, token) => path switch
        {
            "/v1/devices" => Task.FromResult(Response(new { items = new[]
            {
                new { deviceId = other, locationId = Location },
                new { deviceId = Device, locationId = Location }
            } })),
            "/v1/devices/" + Device + "/status" => Task.FromResult(Response(new
            {
                components = new { main = new { motionSensor = new
                {
                    motion = new { value = "active", timestamp = eventAt }
                } } }
            })),
            "/v1/devices/" + other + "/status" => otherResponse.Task.WaitAsync(token),
            "/v1/history/devices" => historyResponse.Task.WaitAsync(token),
            _ => throw new InvalidOperationException("Unexpected test route.")
        }))
        {
            BaseAddress = new Uri("https://api.smartthings.com/v1/")
        };

        var monitor = Monitor();
        var source = new SmartThingsMeasurementSource(new TestHttpClientFactory(client),
            Options.Create(new SmartThingsOptions { MaxConcurrentDeviceReads = 2 }),
            NullLogger<SmartThingsMeasurementSource>.Instance, null!, monitor);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var pending = source.ReadAsync(timeout.Token);
        await monitor.WaitForChangeAsync(timeout.Token);
        Assert.Equal("checking", monitor.Snapshot().Status);
        Assert.Equal(eventAt, monitor.Snapshot().LastMotionAt);
        Assert.False(pending.IsCompleted);

        historyResponse.SetResult(Response(new { items = new[] { Row(eventAt.AddMilliseconds(42), "active") } }));
        await monitor.WaitForChangeAsync(timeout.Token);
        Assert.Equal("fresh", monitor.Snapshot().Status);
        Assert.False(pending.IsCompleted);

        otherResponse.SetResult(Response(new { components = new Dictionary<string, object>() }));
        Assert.Single(await pending, item => item.DeviceId == Device);
    }

    private static SmartThingsMotionMonitor Monitor() => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["PhysicalDisplay:Presence:Enabled"] = "true",
            ["PhysicalDisplay:Presence:SensorDeviceId"] = Device,
            ["PhysicalDisplay:Presence:SensorPointKey"] = PointKey
        }).Build());

    private static Task Poll(SmartThingsMotionMonitor monitor, HttpClient client, DateTimeOffset receivedAt,
        DateTimeOffset? eventAt, bool active)
    {
        var raw = new MeasurementSample("smartthings", Device, "Office", PointKey, "Motion",
            "boolean", null, active ? 1 : 0, eventAt ?? receivedAt)
        {
            ConfirmedAt = receivedAt,
            ProviderReportedAt = eventAt
        };
        return monitor.ObserveAsync(client, Device, Location, [raw], new TestClock(receivedAt), CancellationToken.None);
    }

    private static object Row(DateTimeOffset time, string value, string device = Device) => new
    {
        deviceId = device, capability = "motionSensor", attribute = "motion", component = "main",
        time = time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), epoch = time.ToUnixTimeMilliseconds(), value
    };

    private static HttpResponseMessage Response(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    private static HttpClient Client(Func<CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new StubHandler(send)) { BaseAddress = new Uri("https://api.smartthings.com/v1/") };

    private sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/v1/history/devices", request.RequestUri!.AbsolutePath);
            Assert.Contains($"deviceId={Device}&locationId={Location}&limit=100&oldestFirst=false", request.RequestUri.Query);
            return send(cancellationToken);
        }
    }

    private sealed class TestHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class SourceHandler(Func<string, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request.RequestUri!.AbsolutePath, token);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
