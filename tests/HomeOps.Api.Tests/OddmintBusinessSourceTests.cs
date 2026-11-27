using System.Net;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OddmintBusinessSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 18, 15, 0, TimeSpan.Zero);
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(6);
    private const string EventId = "a4b8f14d31f4441d85381a20200d31a2";

    [Fact]
    public void BusinessProjectionPreservesPeriodsCurrencyAndSimulationBoundaries()
    {
        using var snapshot = JsonDocument.Parse("""
            {
              "schemaVersion":1, "observedAt":"2026-11-26T19:14:00+01:00", "isDemo":false,
              "hq":{"oddtime":"202611-26-18 1:4:00 Oddtime","workPeriod":"none","working":0,
                "daily":[{"date":"2026-11-26","failed":0,"started":6}],
                "staff":[{"name":"Mona","role":"ceo","officeState":"working","workState":"idle","prompt":"private prompt"}]},
              "operations":{"ready":3,"waiting":8,"blocked":2,"ownerDecisions":1,
                "byArea":[{"area":"quant","waiting":2,"blocked":1,"rawRecords":[{"token":"sensitive"}]}]},
              "commercial":{"discovered":10,"productStages":[{"key":"go","count":2}],"medianDiscoveryToDecisionHours":9.5},
              "sources":{"approved":4,"pendingReview":2},
              "content":{"published":1,"ownerAccepted":3,"latestManualMetrics":[
                {"publication":"e210d6f2612e9fb45ad50ca200490e8b","observedOn":"2026-11-25","views":3,"provenance":"manualPublisherReading"}]},
              "finance":{"reportedRevenue":[{"amount":15.8,"currency":"SEK","provenance":"ownerReported"},
                {"amount":3,"currency":"USD","provenance":"ownerReported"}],"reportedOperatingCosts":null},
              "quant":{"activeExperiments":2,"paperTrading":[{"experimentId":"quant-0123456789abcdef01234567","strategyVersionId":"quant-aabbccddaa00bb11cc22dd33","virtualStartCapital":100,"virtualCloseEquity":101,
                "marketDataProvenance":"observedMarketData","name":"confidential product"}],
                "historicalBacktests":[{"backtestId":"quant-11223344556677889900aabb","strategyVersionId":"quant-aabbccddaa00bb11cc22dd33","virtualStartCapital":200,"returnPercent":-2.7,"marketDataProvenance":"syntheticMarketData"}]},
              "events":[{"id":"quant-aa1133557799bbddeeff1234","type":"quantBacktestCompleted","occurredAt":"2026-11-26T18:13:00Z","area":"quant","severity":"info"}]
            }
            """);
        var reading = OddmintBusinessSource.Project(snapshot.RootElement, Now, Freshness, History());
        var data = Assert.IsType<OddmintBusinessData>(reading.Data);

        Assert.Equal(Now.AddMinutes(-1), reading.ObservedAt);
        Assert.Equal("202611-26-18 1:4:00 Oddtime", data.Hq!.Value.GetProperty("oddtime").GetString());
        Assert.Equal("idle", data.Hq.Value.GetProperty("staff")[0].GetProperty("workState").GetString());
        Assert.Equal(3, data.Operations!.Value.GetProperty("ready").GetInt32());
        var row = Assert.Single(data.History);
        Assert.Equal(0, row.Working);
        Assert.Equal(2, row.Blocked);
        Assert.Null(row.Queued);
        Assert.Equal(1, row.OwnerDecisions);
        var revenue = data.Finance!.Value.GetProperty("reportedRevenue");
        Assert.Equal(new[] { "SEK", "USD" }, revenue.EnumerateArray().Select(amount => amount.GetProperty("currency").GetString()));
        Assert.Equal(JsonValueKind.Null, data.Finance.Value.GetProperty("reportedOperatingCosts").ValueKind);
        Assert.Equal(101m, data.Quant!.Value.GetProperty("paperTrading")[0].GetProperty("virtualCloseEquity").GetDecimal());
        Assert.Equal(-2.7m, data.Quant.Value.GetProperty("historicalBacktests")[0].GetProperty("returnPercent").GetDecimal());
        Assert.Equal("syntheticMarketData", data.Quant.Value.GetProperty("historicalBacktests")[0].GetProperty("marketDataProvenance").GetString());
        Assert.Equal("manualPublisherReading", data.Content!.Value.GetProperty("latestManualMetrics")[0].GetProperty("provenance").GetString());
        Assert.Equal("quant-0123456789abcdef01234567", data.Quant.Value.GetProperty("paperTrading")[0].GetProperty("experimentId").GetString());
        Assert.Equal(data.Quant.Value.GetProperty("paperTrading")[0].GetProperty("strategyVersionId").GetString(),
            data.Quant.Value.GetProperty("historicalBacktests")[0].GetProperty("strategyVersionId").GetString());
        Assert.Equal("oddmint-business:quant-aa1133557799bbddeeff1234", Assert.Single(reading.Events!).Id);
        var serialized = JsonSerializer.Serialize(data);
        Assert.DoesNotContain("sensitive", serialized);
        Assert.DoesNotContain("private prompt", serialized);
        Assert.DoesNotContain("confidential product", serialized);
    }

    [Fact]
    public void OverviewCountsPeopleAndSevenCompleteUtcDaysWithoutInferringMonthlyMoney()
    {
        var observedAt = Now.AddMinutes(-1);
        var today = DateOnly.FromDateTime(observedAt.UtcDateTime);
        using var snapshot = JsonSerializer.SerializeToDocument(new
        {
            schemaVersion = 1,
            observedAt,
            isDemo = false,
            hq = new
            {
                mode = "autonomous", working = 7, queued = 11, completedToday = 6,
                staff = new[] { new { workState = "working" }, new { workState = "handlingOwnerRequest" }, new { workState = "idle" } },
                daily = Enumerable.Range(0, 7).Select(offset => new { date = today.AddDays(offset - 6), completed = offset })
            },
            operations = new { blocked = 2, ownerDecisions = 3, activeInitiatives = 4 },
            finance = new
            {
                reportedRevenue = new[] { new { currency = "SEK", amount = 120, observedAt, provenance = "ownerReportedVerified" } }
            },
            quant = new { activeExperiments = 9 }
        });
        var overview = Assert.IsType<OddmintBusinessData>(
            OddmintBusinessSource.Project(snapshot.RootElement, Now, Freshness, History()).Data).Overview!;
        Assert.Equal(("autonomous", 2, 3, 11, 2, 3, 4, 6, 21L),
            (overview.Mode, overview.Working, overview.StaffCount, overview.Queued, overview.Blocked,
                overview.OwnerDecisions, overview.ActiveInitiatives, overview.CompletedToday, overview.CompletedSevenDays));
        Assert.Null(overview.MonthRevenue);
        Assert.Null(overview.MonthCosts);
        Assert.DoesNotContain("Experiment", JsonSerializer.Serialize(overview), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":2,"observedAt":"2026-11-26T18:14:00Z","isDemo":false,"hq":{"working":0}}""")]
    [InlineData("""{"schemaVersion":1,"observedAt":"2026-11-26T18:14:00","isDemo":false,"hq":{"working":0}}""")]
    [InlineData("""{"schemaVersion":1,"observedAt":"2026-11-26T20:00:00Z","isDemo":false,"hq":{"working":0}}""")]
    [InlineData("""{"schemaVersion":1,"observedAt":"2026-11-26T18:14:00Z","hq":{"working":0}}""")]
    [InlineData("""{"schemaVersion":1,"observedAt":"2026-11-26T18:14:00Z","isDemo":false,"hq":[]}""")]
    public void UnsupportedMalformedOrEmptyExportIsRejected(string payload)
    {
        using var snapshot = JsonDocument.Parse(payload);
        Assert.Throws<InvalidDataException>(() => OddmintBusinessSource.Project(snapshot.RootElement, Now, Freshness, History()));
    }

    [Fact]
    public void DemoIsDistinctFromLiveAndNeverAdvancesHistory()
    {
        using var snapshot = JsonDocument.Parse(Payload(Now, demo: true));
        var reading = OddmintBusinessSource.Project(snapshot.RootElement, Now, Freshness, History());
        var data = Assert.IsType<OddmintBusinessData>(reading.Data);
        Assert.True(data.IsDemo);
        Assert.Null(data.Operations);
        Assert.Empty(data.History);
        Assert.Null(reading.Events);
    }

    [Fact]
    public void EventsUseSourceTimeAndSurviveRestartWithoutDuplication()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = "activity.json";
            var activity = new OperationsActivity(path, directory.FullName, NullLogger<OperationsActivity>.Instance);
            using var snapshot = JsonDocument.Parse(Payload(Now));
            var reading = OddmintBusinessSource.Project(snapshot.RootElement, Now, Freshness, History());
            var published = Assert.Single(reading.Events!);
            Assert.Equal("oddmint-business:" + EventId, published.Id);
            Assert.Equal(Now.AddMinutes(-4), published.SourceTime);
            Assert.Equal(Now, published.ObservedAt);
            Assert.Equal("event", published.Origin);
            activity.Observe("oddmintBusiness", "online", Now, reading.Events, null);
            Assert.Single(activity.Latest(Now));

            var restarted = new OperationsActivity(path, directory.FullName, NullLogger<OperationsActivity>.Instance);
            var again = OddmintBusinessSource.Project(snapshot.RootElement, Now.AddSeconds(45), Freshness, History());
            restarted.Observe("oddmintBusiness", "online", Now.AddSeconds(45), again.Events, null);
            Assert.Equal(Now, Assert.Single(restarted.Latest(Now.AddSeconds(45))).ObservedAt);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void HourlyHistoryPersistsQualifiedSamplesAndKeepsLatestWithinTheHour()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            OddmintBusinessHistory Open() => new("business-v1.json", directory.FullName, NullLogger.Instance);
            var history = Open();
            var first = new OddmintBusinessHour(Now, 0, 2, 3, 6, 1, null, null, 4);
            history.Observe(first, Now);
            var next = first with { ObservedAt = Now.AddMinutes(7), Blocked = 2 };
            history.Observe(next, next.ObservedAt);
            Assert.Equal(next, Assert.Single(Open().Observe(null, next.ObservedAt)));
            Assert.Empty(Open().Observe(null, Now.AddDays(15)));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task FailedHttpRetainsLastGoodAndOldCacheIsReachableWithoutRepublishingEvents()
    {
        var clock = new TestClock(Now);
        using var handler = new TestHandler { Body = Payload(Now) };
        var options = Options.Create(new OperationsOptions { OddmintBusiness = new()
        {
            Url = "http://127.0.0.1:5188/api/telemetry/v1/business", StaleAfterSeconds = (int)Freshness.TotalSeconds,
            HistoryPath = ""
        } });
        var source = new OddmintBusinessSource(options, new TestEnvironment(), handler, clock,
            NullLogger<OddmintBusinessSource>.Instance);
        using var collector = new OperationsCollector([source], clock, NullLogger<OperationsCollector>.Instance);
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Equal("ready", collector.Snapshot().Sources["oddmintBusiness"].Status);
        handler.Status = HttpStatusCode.ServiceUnavailable;
        clock.Current = Now.AddMinutes(1);
        await collector.RefreshAsync(source, CancellationToken.None);
        var offline = collector.Snapshot().Sources["oddmintBusiness"];
        Assert.Equal("offline", offline.Status);
        Assert.Equal(Now, offline.LastObservationAt);
        Assert.IsType<OddmintBusinessData>(offline.Data);

        handler.Status = HttpStatusCode.OK;
        clock.Current = Now.AddMinutes(10);
        Assert.Null((await source.ReadAsync(CancellationToken.None)).Events);
        await collector.RefreshAsync(source, CancellationToken.None);
        var stale = collector.Snapshot().Sources["oddmintBusiness"];
        Assert.Equal("online", stale.Availability);
        Assert.Equal("stale", stale.Status);
        Assert.Equal(Now, stale.LastObservationAt);
        handler.Body = Payload(clock.Current);
        await collector.RefreshAsync(source, CancellationToken.None);
        Assert.Equal("ready", collector.Snapshot().Sources["oddmintBusiness"].Status);
        Assert.All(handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
    }

    private static OddmintBusinessHistory History() => new(null, Directory.GetCurrentDirectory(), NullLogger.Instance);

    private static string Payload(DateTimeOffset observed, bool demo = false)
    {
        var recent = new { id = EventId, type = "productGo", occurredAt = observed.AddMinutes(-4), area = "commercial", severity = "info" };
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1, observedAt = observed, isDemo = demo,
            hq = new { working = 0 },
            operations = new { ready = 3, blocked = 1 },
            events = new[] { recent, recent, recent with { id = "private title" }, recent with { occurredAt = observed.AddMinutes(1) } }
        });
    }

    private sealed class TestClock(DateTimeOffset time) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = time;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private sealed class TestHandler : HttpMessageHandler, IHttpClientFactory
    {
        public string Body { get; set; } = "";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<HttpMethod> Methods { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "HomeOps.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
