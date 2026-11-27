using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomeOps.Api.Forecast;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OverviewExternalSourcesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
    private const string WarningFeed = """
        [
          {"id":11,"event":{"sv":"Snöfall"},"warningAreas":[
            {"id":1,"approximateStart":"2026-11-27T11:00:00Z","approximateEnd":"2026-11-28T08:00:00Z",
             "published":"2026-11-27T08:59:00Z","areaName":{"sv":"Testområdet"},
             "warningLevel":{"sv":"Orange","code":"ORANGE"},"eventDescription":{"sv":"Snöfall i testområdet"},
             "area":{"type":"Feature","geometry":{"type":"Polygon","coordinates":[
               [[11,56],[13,56],[13,59],[11,59],[11,56]],
               [[11.1,56.1],[11.2,56.1],[11.2,56.2],[11.1,56.2],[11.1,56.1]]
             ]}}},
            {"id":2,"approximateStart":"2026-11-26T07:00:00Z","approximateEnd":"2026-11-26T11:00:00Z",
             "warningLevel":{"sv":"Gul","code":"YELLOW"},"area":null},
            {"id":3,"warningLevel":{"sv":"Meddelande","code":"MESSAGE"},"area":null}
          ]},
          {"id":12,"event":{"sv":"Högt flöde"},"warningAreas":[
            {"id":4,"warningLevel":{"sv":"Gul","code":"YELLOW"},"area":null}
          ]}
        ]
        """;

    [Theory]
    [InlineData("online", "online", "online")]
    [InlineData("online", "transport", "partial")]
    [InlineData("reply", "transport", "partial")]
    [InlineData("transport", "transport", "outage")]
    [InlineData("dns", "dns", "dnsProblem")]
    [InlineData("dns", "transport", "unknown")]
    [InlineData("transport", "deferred", "unknown")]
    public void Internet_DistinguishesFailedEndpointFromBroaderFailure(string first, string second, string state)
    {
        Assert.Equal(state, InternetOperationsSource.Classify([new("One", first), new("Two", second)]));
    }

    [Fact]
    public void Internet_DebouncesOutageAndRecoveryAndPreservesObservationTime()
    {
        var transitions = new InternetTransitions();
        Assert.Equal("online", transitions.Observe("online", Now, 3, 2).State);
        Assert.Equal("online", transitions.Observe("online", Now.AddMinutes(2), 3, 2).State);
        Assert.True(transitions.Observe("outage", Now.AddMinutes(4), 3, 2).Checking);
        Assert.False(transitions.Observe("online", Now.AddMinutes(6), 3, 2).Checking);
        Assert.Null(transitions.Observe("outage", Now.AddMinutes(8), 3, 2).Activity);
        Assert.Null(transitions.Observe("outage", Now.AddMinutes(10), 3, 2).Activity);

        var outage = transitions.Observe("outage", Now.AddMinutes(12), 3, 2);
        Assert.Equal("outage", outage.State);
        Assert.Equal("internetOutage", outage.Activity?.Type);
        Assert.Null(outage.Activity?.SourceTime);
        Assert.Equal(Now.AddMinutes(12), outage.Activity?.ObservedAt);
        Assert.Null(transitions.Observe("outage", Now.AddMinutes(14), 3, 2).Activity);

        Assert.Equal("outage", transitions.Observe("online", Now.AddMinutes(16), 3, 2).State);
        var recovery = transitions.Observe("online", Now.AddMinutes(18), 3, 2);
        Assert.Equal("online", recovery.State);
        Assert.Equal("internetRecovered", recovery.Activity?.Type);
    }

    [Fact]
    public async Task Internet_ValidatesDnsAnswerAndHonorsRetryAfterPerEndpoint()
    {
        var goodResponse = """{"Status":0,"Answer":[{"type":1,"data":"8.8.8.8"}]}""";
        var calls = 0;
        var clients = new StubFactory(request =>
        {
            Assert.Contains(request.Headers.Accept, value => value.MediaType == "application/dns-json");
            if (request.RequestUri?.Host == "one.example")
            {
                Assert.Equal(1, Interlocked.Increment(ref calls));
                return new(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(30)) }
                };
            }

            return new(HttpStatusCode.OK) { Content = new StringContent(goodResponse) };
        });
        var options = new OperationsOptions();
        options.Internet.Probes =
        [
            new() { Name = "One", Url = "https://one.example/dns-query" },
            new() { Name = "Two", Url = "https://two.example/dns-query" }
        ];
        var source = new InternetOperationsSource(Options.Create(options), clients, new TestClock());

        var first = Assert.IsType<InternetData>((await source.ReadAsync(default)).Data);
        var second = Assert.IsType<InternetData>((await source.ReadAsync(default)).Data);

        Assert.Equal("reply", first.Checks[0].State);
        Assert.Equal("deferred", second.Checks[0].State);
        Assert.Null(second.Checks[0].ResponseTimeMs);
        Assert.Equal("online", second.Checks[1].State);
        Assert.NotNull(second.ResponseTimeMs);
    }

    [Theory]
    [InlineData(57.2, 12.5, true)]
    [InlineData(56.1, 11.5, true)]
    [InlineData(56.15, 11.15, false)]
    [InlineData(57.2, 14.0, false)]
    public void Smhi_FiltersPolygonsHolesExpiredWarningsAndMessages(double latitude, double longitude, bool match)
    {
        using var document = JsonDocument.Parse(WarningFeed);
        var data = SmhiWarningsOperationsSource.Project(document.RootElement, latitude, longitude, Now);

        Assert.False(data.GeographicCoverageComplete);
        Assert.Equal(Now, data.RetrievedAt);
        if (match)
        {
            var warning = Assert.Single(data.Warnings);
            Assert.Equal("11:1", warning.Id);
            Assert.Equal("ORANGE", warning.Level);
            Assert.Equal("Orange", warning.LevelLabel);
            Assert.Equal("Snöfall i testområdet", warning.Title);
            Assert.Equal(Now.AddMinutes(-1), warning.PublishedAt);
            Assert.Equal(Now.AddHours(2), warning.StartsAt);
            Assert.Equal(Now.AddHours(23), warning.EndsAt);
        }
        else
        {
            Assert.Empty(data.Warnings);
        }
    }

    [Fact]
    public void Smhi_MatchesASecondPolygonAndKeepsUnknownEndTime()
    {
        using var document = JsonDocument.Parse("""
            [{"id":18,"event":{"sv":"Snöfall"},"warningAreas":[
              {"id":9,"approximateStart":"2026-11-27T08:00:00Z",
               "published":"2026-11-27T08:59:00Z","areaName":{"sv":"Testområdet"},
               "warningLevel":{"sv":"Röd","code":"RED"},
               "area":{"type":"Feature","geometry":{"type":"MultiPolygon","coordinates":[
                 [[[13,56],[13.5,56],[13.5,56.5],[13,56.5],[13,56]]],
                 [[[11,56],[12,56],[12,57],[11,57],[11,56]]]
               ]}}}
            ]}]
            """);

        var data = SmhiWarningsOperationsSource.Project(document.RootElement, 56.5, 11.5, Now);

        Assert.True(data.GeographicCoverageComplete);
        var warning = Assert.Single(data.Warnings);
        Assert.Equal("RED", warning.Level);
        Assert.Null(warning.EndsAt);
    }

    [Fact]
    public async Task Smhi_ReusesEtagAndDoesNotReemitUnchangedWeatherWarning()
    {
        var calls = 0;
        var clients = new StubFactory(request =>
        {
            Assert.Equal(SmhiWarningsOperationsSource.WarningsUrl, request.RequestUri?.AbsoluteUri);
            if (++calls == 1)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(WarningFeed),
                    Headers = { ETag = new EntityTagHeaderValue("\"test\"") }
                };
            }

            Assert.Equal("\"test\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return new(HttpStatusCode.NotModified);
        });
        var clock = new TestClock();
        var source = new SmhiWarningsOperationsSource(Options.Create(new OperationsOptions()),
            Options.Create(new SmhiForecastOptions { Latitude = 57.2, Longitude = 12.5 }), clients, clock);

        var first = await source.ReadAsync(default);
        var activity = Assert.Single(first.Events!);
        Assert.Equal("weatherWarning", activity.Type);
        Assert.Equal(Now.AddMinutes(-1), activity.SourceTime);
        Assert.Equal(Now, activity.ObservedAt);

        clock.Current = Now.AddMinutes(2);
        var second = await source.ReadAsync(default);
        Assert.Null(second.Events);
        Assert.Equal(clock.Current, second.ObservedAt);
        Assert.Single(Assert.IsType<SmhiWarningsData>(second.Data).Warnings);

        clock.Current = Now.AddDays(2);
        Assert.Empty(Assert.IsType<SmhiWarningsData>((await source.ReadAsync(default)).Data).Warnings);
        Assert.Equal(3, calls);
    }

    private sealed class StubFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(respond));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => Current;
    }
}
