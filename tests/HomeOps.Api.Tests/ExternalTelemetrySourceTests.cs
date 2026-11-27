using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ExternalTelemetrySourceTests
{
    private static readonly DateTimeOffset LateNovember = new(2026, 11, 26, 23, 20, 0, TimeSpan.Zero);
    private const string Admin = "synthetic_credential_should_not_appear";
    private const string OAuth = "waka_tok_synthetic_credential_should_not_appear";

    [Fact]
    public async Task MissingCredentialsAndPluginKeysDoNotSendRequests()
    {
        var clock = new TestClock(LateNovember);
        using var transport = new TestTransport(_ => throw new InvalidOperationException("Unexpected request"));
        var settings = new OperationsOptions();
        Assert.True((await new OpenAiUsageSource(Options.Create(settings), transport, clock).ReadAsync(default)).NotConfigured);
        Assert.True((await new WakaTimeSource(Options.Create(settings), transport, clock).ReadAsync(default)).NotConfigured);
        settings.WakaTime.OAuthAccessToken = "waka_synthetic_plugin_key";
        var rejectedPluginKey = await new WakaTimeSource(Options.Create(settings), transport, clock).ReadAsync(default);
        Assert.True(rejectedPluginKey.NotConfigured);
        Assert.Null(rejectedPluginKey.Data);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task CostsUsePagedUtcBucketsAndSeparateCurrenciesWhileOptionalFailureIsolated()
    {
        var clock = new TestClock(LateNovember);
        using var transport = new TestTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.openai.com", request.RequestUri!.Host);
            Assert.Equal(Admin, request.Headers.Authorization?.Parameter);
            if (request.RequestUri.AbsolutePath.EndsWith("/costs", StringComparison.Ordinal))
            {
                return request.RequestUri.Query.Contains("&page=", StringComparison.Ordinal)
                    ? Page([Bucket(LateNovember.UtcDateTime.Date, new { project_id = "proj_alpha", amount = new { value = .01m, currency = "usd" } },
                            new { project_id = "proj_beta", amount = new { value = .31m, currency = "eur" } })])
                    : Page([Bucket(LateNovember.UtcDateTime.Date.AddDays(-1),
                        new { project_id = "proj_alpha", amount = new { value = 1.05m, currency = "usd" } })], "opaque /+ marker");
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/images", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(Admin) };
            }
            return request.RequestUri.AbsolutePath.EndsWith("/completions", StringComparison.Ordinal)
                ? Page([Bucket(LateNovember.UtcDateTime.Date, new { model = Admin, input_tokens = 400,
                        output_tokens = 12, input_cached_tokens = 100, num_model_requests = 4 })])
                : Page([]);
        });
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, clock);
        var reading = await source.ReadAsync(default);
        var data = Assert.IsType<OpenAiUsageData>(reading.Data);

        Assert.Equal("UTC", data.Timezone);
        Assert.False(data.CreditsAvailable);
        Assert.Equal(LateNovember, data.CostReportedThrough);
        Assert.Equal(new DateOnly(2026, 11, 26), data.Days[^1].Date);
        Assert.Equal(.01m, Assert.Single(data.Today, amount => amount.Currency == "USD").Amount);
        Assert.Equal(1.06m, Assert.Single(data.MonthToDate, amount => amount.Currency == "USD").Amount);
        Assert.Equal(.31m, Assert.Single(data.LastSevenDays, amount => amount.Currency == "EUR").Amount);
        Assert.Equal(1.06m, Assert.Single(Assert.Single(data.Projects, project => project.Name == "proj_alpha").Amounts).Amount);
        Assert.True(data.Coverage.Today);
        Assert.False(data.Coverage.LastSevenDays);
        Assert.False(data.Days[0].Reported);
        Assert.Equal("images", Assert.Single(data.MissingSections));
        var model = Assert.Single(data.Models);
        Assert.Equal(400, model.InputTokens);
        Assert.Equal(100, model.CachedInputTokens);
        Assert.Equal("Okänd modell", model.Name);
        Assert.DoesNotContain(Admin, JsonSerializer.Serialize(data));
        Assert.Contains(transport.Requests, uri => uri.Query.Contains("&page=opaque%20%2F%2B%20marker"));
    }

    [Fact]
    public async Task OpenAiHonorsRetryAfterAndNeverLeaksRejectedToken()
    {
        var clock = new TestClock(LateNovember);
        var fail = true;
        using var transport = new TestTransport(_ =>
        {
            if (!fail)
            {
                return Page([]);
            }
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(20)) },
                ReasonPhrase = Admin,
                Content = new StringContent(Admin)
            };
        });
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, clock);

        var failure = await Assert.ThrowsAsync<TelemetryRequestException>(() => source.ReadAsync(default));
        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.DoesNotContain(Admin, failure.ToString());
        Assert.Single(transport.Requests);

        fail = false;
        clock.Now = LateNovember.AddMinutes(19);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.ReadAsync(default));
        Assert.Single(transport.Requests);
        clock.Now = LateNovember.AddMinutes(20);
        Assert.NotNull((await source.ReadAsync(default)).Data);
        Assert.True(transport.Requests.Count > 1);
    }

    [Fact]
    public async Task OpenAiRejectsAnOverlappingPaginationBucket()
    {
        var clock = new TestClock(LateNovember);
        using var transport = new TestTransport(request => Page(
            [Bucket(LateNovember.UtcDateTime.Date, new { amount = new { value = .01m, currency = "usd" } })],
            request.RequestUri!.Query.Contains("&page=", StringComparison.Ordinal) ? null : "next"));
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, clock);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(default));
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task WakaTimeUsesStockholmCalendarAndPreservesMissingActivityAndSecret()
    {
        var now = new DateTimeOffset(2026, 3, 28, 23, 30, 0, TimeSpan.Zero);
        var clock = new TestClock(now);
        using var transport = new TestTransport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("wakatime.com", request.RequestUri!.Host);
            Assert.Equal(OAuth, request.Headers.Authorization?.Parameter);
            Assert.Contains("start=2026-03-23&end=2026-03-29", request.RequestUri.Query);
            Assert.Contains("timezone=Europe%2FStockholm", request.RequestUri.Query);
            return Response("""{"data":[{"range":{"date":"2026-03-28","timezone":"Europe/Stockholm","end":"2026-03-28T22:59:59Z"},"grand_total":{"total_seconds":120.5},"projects":[{"name":"HomeOps","total_seconds":120.5}],"editors":[{"name":"Codex CLI","total_seconds":120.5}]}]}""");
        });
        var source = new WakaTimeSource(Settings(waka: OAuth), transport, clock);
        var reading = await source.ReadAsync(default);
        var data = Assert.IsType<WakaTimeData>(reading.Data);

        Assert.Null(data.TodaySeconds);
        Assert.Equal(120.5m, data.SevenDaySeconds);
        Assert.False(data.Complete);
        Assert.Null(data.Days[^1].Seconds);
        Assert.Equal(DateTimeOffset.Parse("2026-03-28T22:59:59Z"), data.ReportedThrough);
        Assert.Equal(data.ReportedThrough, reading.ObservedAt);
        Assert.Equal("HomeOps", Assert.Single(data.Projects).Name);
        Assert.Equal("Codex CLI", Assert.Single(data.Editors).Name);
        Assert.DoesNotContain(OAuth, JsonSerializer.Serialize(data));
    }

    [Fact]
    public async Task WakaTimeExpiredTokenUsesSafeErrorAndBackoff()
    {
        var clock = new TestClock(LateNovember);
        using var transport = new TestTransport(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(OAuth),
            ReasonPhrase = OAuth
        });
        var source = new WakaTimeSource(Settings(waka: OAuth), transport, clock);
        var failure = await Assert.ThrowsAsync<TelemetryRequestException>(() => source.ReadAsync(default));
        Assert.DoesNotContain(OAuth, failure.ToString());
        Assert.Single(transport.Requests);
        clock.Now = LateNovember.AddMinutes(10);
        await Assert.ThrowsAsync<HttpRequestException>(() => source.ReadAsync(default));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public void WakaTimeOnlyUsesProviderReportedAiClassification()
    {
        using var raw = JsonDocument.Parse($$"""{"data":[{"range":{"date":"2026-11-27"},"grand_total":{"total_seconds":21,"ai_sessions":1,"ai_additions":7,"human_deletions":2},"projects":[{"name":"{{OAuth}}","total_seconds":21}]}]}""");
        var start = new DateOnly(2026, 11, 21);
        var today = new DateOnly(2026, 11, 27);
        var data = WakaTimeSource.Project(raw.RootElement, start, today, LateNovember, OAuth);
        Assert.Equal(21, data.TodaySeconds);
        Assert.Equal(1, data.Ai?.Sessions);
        Assert.Equal(7, data.Ai?.AiAdditions);
        Assert.Null(data.Ai?.HumanAdditions);
        Assert.Equal(2, data.Ai?.HumanDeletions);
        Assert.Empty(data.Projects);
        Assert.DoesNotContain(OAuth, JsonSerializer.Serialize(data));
    }

    private static IOptions<OperationsOptions> Settings(string? admin = null, string? waka = null) =>
        Options.Create(new OperationsOptions
        {
            OpenAiUsage = new OpenAiUsageOptions { AdminApiKey = admin },
            WakaTime = new WakaTimeOptions { OAuthAccessToken = waka }
        });

    private static object Bucket(DateTime day, params object[] results) => new
    {
        start_time = new DateTimeOffset(day).ToUnixTimeSeconds(),
        end_time = new DateTimeOffset(day.AddDays(1)).ToUnixTimeSeconds(),
        results
    };

    private static HttpResponseMessage Page(object[] data, string? next = null) =>
        Response(JsonSerializer.Serialize(new { data, has_more = next is not null, next_page = next }));

    private static HttpResponseMessage Response(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestTransport(Func<HttpRequestMessage, HttpResponseMessage> reply) : IHttpClientFactory, IDisposable
    {
        private readonly TestHandler _handler = new(reply);
        public ConcurrentBag<Uri> Requests => _handler.Requests;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
        public void Dispose() => _handler.Dispose();
    }

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public ConcurrentBag<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(reply(request));
        }
    }
}
