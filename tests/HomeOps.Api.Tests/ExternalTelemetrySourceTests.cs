using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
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
        Assert.Contains("completions", data.IncompleteUsageSections);
        Assert.DoesNotContain("images", data.IncompleteUsageSections);
        var model = Assert.Single(data.Models);
        Assert.Equal(400, model.InputTokens);
        Assert.Equal(100, model.CachedInputTokens);
        Assert.Equal("Okänd modell", model.Name);
        Assert.Equal(412, data.TodayTokens);
        Assert.False(data.TodayTokensComplete);
        Assert.Equal(1.06m, Assert.Single(Assert.Single(data.MonthProjects, project => project.Name == "proj_alpha").Amounts).Amount);
        Assert.DoesNotContain(Admin, JsonSerializer.Serialize(data));
        Assert.Contains(transport.Requests, uri => uri.Query.Contains("&page=opaque%20%2F%2B%20marker"));
    }

    [Fact]
    public async Task OpenAiTodayTokensExcludeOlderBucketsAndMonthProjectsExcludePriorMonth()
    {
        var now = new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.Zero);
        var today = now.UtcDateTime.Date;
        using var transport = new TestTransport(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/costs", StringComparison.Ordinal))
                return Page([
                    Bucket(today.AddDays(-2), new { project_id = "proj_previous", amount = new { value = 12m, currency = "usd" } }),
                    Bucket(today.AddDays(-1), new { project_id = "proj_current", amount = new { value = 3.2m, currency = "usd" } }),
                    Bucket(today)]);
            if (path.EndsWith("/completions", StringComparison.Ordinal))
                return Page([
                    Bucket(today.AddDays(-1), new { input_tokens = 500, output_tokens = 25 }),
                    Bucket(today, new { input_tokens = 12, output_tokens = 4 })]);
            if (path.EndsWith("/embeddings", StringComparison.Ordinal))
                return Page([Bucket(today, new { input_tokens = 5 })]);
            return Page([]);
        });
        var settings = Settings(admin: Admin);
        settings.Value.OpenAiUsage.MonthToDateAlertAmount = 3;
        var source = new OpenAiUsageSource(settings, transport, new TestClock(now));
        var data = Assert.IsType<OpenAiUsageData>((await source.ReadAsync(default)).Data);

        Assert.Equal(21, data.TodayTokens);
        Assert.True(data.TodayTokensComplete);
        Assert.Equal("proj_current", Assert.Single(data.MonthProjects).Name);
        Assert.Equal(2, data.Projects.Length);
        Assert.True(data.MonthCostAlertActive);
        Assert.Equal(7, transport.Requests.Count);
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
        await Assert.ThrowsAsync<OperationsDeferredException>(() => source.ReadAsync(default));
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
    public async Task ProjectCatalogRefreshPublishesWholePagesAndKeepsLastGoodNamesOnFailure()
    {
        var clock = new TestClock(LateNovember);
        var version = 0;
        using var transport = new TestTransport(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/projects"))
            {
                Assert.Contains("include_archived=true", uri.Query);
                Assert.Contains("limit=100", uri.Query);
                if (!uri.Query.Contains("after="))
                    return CatalogPage([Project("p1", version == 1 ? "Resident" : "Renamed")], "p1");
                Assert.Contains("after=p1", uri.Query);
                return version switch
                {
                    0 or 2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    1 => CatalogPage([Project("p2", "Idle")]),
                    _ => CatalogPage([Project("p2", "Idle"), Project("p3", "Video & Audio")])
                };
            }
            if (uri.AbsolutePath.EndsWith("/costs"))
                return Page([Bucket(clock.Now.UtcDateTime.Date, Charge("p1", 1 + version))]);
            if (uri.AbsolutePath.EndsWith("/completions"))
                return Page([Bucket(clock.Now.UtcDateTime.Date, new { project_id = "p1", model = "m", num_model_requests = version + 1 })]);
            return Page([]);
        });
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, clock);
        async Task<OpenAiUsageData> Poll(int revision)
        {
            version = revision;
            clock.Now = LateNovember.AddHours(revision);
            return Assert.IsType<OpenAiUsageData>((await source.ReadAsync(default)).Data);
        }
        var unavailable = await Poll(0);
        Assert.Equal(new OpenAiCatalogStatus("unavailable", null), unavailable.ProjectCatalog);
        Assert.Equal("unknown", Assert.Single(unavailable.ProjectReports).Kind);

        var first = await Poll(1);
        Assert.Equal(new OpenAiCatalogStatus("fresh", clock.Now), first.ProjectCatalog);
        Assert.Equal(2, first.ProjectReports.Length);
        Assert.Empty(first.ProjectReports.Single(p => p.Name == "Idle").Today);

        var stale = await Poll(2);
        Assert.Equal(new OpenAiCatalogStatus("stale", first.ProjectCatalog.LastSuccessAt), stale.ProjectCatalog);
        var resident = stale.ProjectReports.Single(p => p.Id == "p1");
        Assert.Equal("Resident", resident.Name);
        Assert.Equal(3, Assert.Single(resident.Today).Amount);
        Assert.Equal(3, Assert.Single(resident.Usage).Requests);

        var refreshed = await Poll(3);
        Assert.Equal(new OpenAiCatalogStatus("fresh", clock.Now), refreshed.ProjectCatalog);
        Assert.Equal(["Idle", "Renamed", "Video & Audio"], refreshed.ProjectReports.Select(p => p.Name));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ProjectsReconcileAcrossUtcPeriodsAndCurrenciesWithoutConflatingUsageOrAttribution(bool activeDefault, bool billedDefault)
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);
        var today = now.UtcDateTime.Date;
        const decimal tiny = 0.00000000000000000001m;
        using var transport = new TestTransport(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/projects"))
                return CatalogPage([Project("p", "Resident"), Project("d", "Default project"),
                    Project("idle", "Idle"), Project("a", "Archive", "archived"), Project("gone", "Gone", "archived")]);
            if (uri.AbsolutePath.EndsWith("/costs"))
                return Page(Enumerable.Range(0, 30).Select(offset => Bucket(today.AddDays(-offset), offset switch
                {
                    0 => [Charge("p", tiny, "eur"), Charge(null, 2), Charge("unknown-id", 3),
                        Charge("offset", -4), Charge("offset", 4), Charge("d", billedDefault ? -1 : 0)],
                    1 => [Charge("p", 1)],
                    2 => [Charge("p", 2)],
                    6 => [Charge("p", 6)],
                    7 => [Charge("p", 7)],
                    29 => [Charge("a", -1)],
                    _ => []
                })).ToArray());
            Assert.Contains("group_by=project_id&group_by=model", uri.Query);
            if (uri.AbsolutePath.EndsWith("/completions"))
                return Page([Bucket(today,
                    new { project_id = "p", model = "m", num_model_requests = 2, input_tokens = 4, output_tokens = 3, input_cached_tokens = 2 },
                    new { project_id = "d", model = "m", num_model_requests = activeDefault ? 1 : 0, input_tokens = 0, output_tokens = 0, input_cached_tokens = 0 },
                    new { project_id = "p", model = "m2", num_model_requests = 3, input_tokens = 7, output_tokens = 1, input_cached_tokens = 4 })]);
            object row = uri.AbsolutePath.Split('/')[^1] switch
            {
                "images" => new { project_id = "p", model = "m", images = 2, num_model_requests = 1 },
                "audio_speeches" => new { project_id = "p", model = "m", characters = 40 },
                "audio_transcriptions" => new { project_id = "p", model = "m", seconds = 3 },
                "embeddings" => new { project_id = "p", model = "m", input_tokens = 14 },
                _ => throw new InvalidOperationException()
            };
            return Page([Bucket(today, row)]);
        });
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, new TestClock(now));
        var data = Assert.IsType<OpenAiUsageData>((await source.ReadAsync(default)).Data);
        Assert.Equal(new OpenAiCostCoverage(true, true, true, true), data.Coverage);
        Assert.DoesNotContain(data.ProjectReports, p => p.Id == "gone");
        Assert.Equal(activeDefault || billedDefault, data.ProjectReports.Any(p => p.Kind == "default" && p.Id == "d"));
        Assert.Equal("unknown", data.ProjectReports.Single(p => p.Id == "unknown-id").Kind);
        Assert.Equal("unattributed", data.ProjectReports.Single(p => p.Id is null).Kind);
        Assert.Equal("archived", data.ProjectReports.Single(p => p.Id == "a").Kind);
        Assert.Equal(0, Assert.Single(data.ProjectReports.Single(p => p.Id == "offset").Today).Amount);
        var idle = data.ProjectReports.Single(p => p.Id == "idle");
        Assert.Empty(idle.Usage);
        Assert.Empty(idle.MonthToDate);
        var resident = data.ProjectReports.Single(p => p.Id == "p");
        Assert.Equal("0.00000000000000000001", Assert.Single(resident.Today).AmountExact);
        Assert.Equal(3, resident.MonthToDate.Single(x => x.Currency == "USD").Amount);
        Assert.Equal(9, resident.LastSevenDays.Single(x => x.Currency == "USD").Amount);
        Assert.Equal(16, resident.LastThirtyDays.Single(x => x.Currency == "USD").Amount);
        Assert.Equal(3m / (billedDefault ? 7m : 8m), resident.MonthShare.Single(x => x.Currency == "USD").Fraction);
        Assert.Equal(1m, resident.MonthShare.Single(x => x.Currency == "EUR").Fraction);
        foreach (var amount in data.MonthToDate)
            Assert.Equal(amount.Amount, data.ProjectReports.SelectMany(p => p.MonthToDate).Where(x => x.Currency == amount.Currency).Sum(x => x.Amount));

        var metrics = resident.Usage.ToDictionary(metric => metric.Kind);
        Assert.Equal(5, metrics["completions"].Requests);
        Assert.Equal(11, metrics["completions"].InputTokens);
        Assert.Equal(4, metrics["completions"].OutputTokens);
        Assert.Equal(6, metrics["completions"].CachedInputTokens);
        Assert.Equal(14, metrics["embeddings"].InputTokens);
        Assert.Equal(2, metrics["images"].Images);
        Assert.Equal(40, metrics["audio_speeches"].Characters);
        Assert.Equal(3, metrics["audio_transcriptions"].Seconds);
        Assert.Equal(29, data.TodayTokens);
        Assert.Equal(activeDefault ? 6 : 5, data.Usage.Single(metric => metric.Kind == "completions").Requests);
        Assert.Equal(activeDefault ? 3 : 2, data.Models.Single(m => m.Name == "m" && m.Kind == "completions").Requests);
        Assert.Equal(3, data.Models.Single(m => m.Name == "m2" && m.Kind == "completions").Requests);
        Assert.Contains(data.MonthProjects, p => p.Name == "Utan projekt");
    }

    [Fact]
    public async Task ShortOrMissingUtcCostBucketsPreserveSubtotalsAndOnlyKnownProjectShares()
    {
        var day = LateNovember.UtcDateTime.Date;
        using var transport = new TestTransport(request => request.RequestUri!.AbsolutePath.EndsWith("/costs")
            ? Page([new { start_time = new DateTimeOffset(day).ToUnixTimeSeconds(), end_time = new DateTimeOffset(day.AddHours(1)).ToUnixTimeSeconds(),
                results = new[] { Charge("one", .01m), Charge("two", .03m), Charge("one", .1m, "eur"), Charge("two", -.1m, "eur") } }])
            : request.RequestUri.AbsolutePath.EndsWith("/projects") ? CatalogPage([Project("idle", "Idle")]) : Page([]));
        var source = new OpenAiUsageSource(Settings(admin: Admin), transport, new TestClock(LateNovember));
        var data = Assert.IsType<OpenAiUsageData>((await source.ReadAsync(default)).Data);
        Assert.Equal(new OpenAiCostCoverage(false, false, false, false), data.Coverage);
        Assert.Equal(new DateTimeOffset(day.AddHours(1)), data.CostReportedThrough);
        var report = data.ProjectReports.Single(p => p.Id == "one");
        Assert.Equal(.01m, report.Today.Single(amount => amount.Currency == "USD").Amount);
        Assert.Equal(.25m, report.MonthShare.Single(share => share.Currency == "USD").Fraction);
        Assert.Null(report.MonthShare.Single(share => share.Currency == "EUR").Fraction);
        Assert.All(data.ProjectReports.Single(p => p.Id == "idle").MonthShare, share => Assert.Null(share.Fraction));
    }

    private static object Project(string id, string name, string status = "active") => new { id, name, status };
    private static object Charge(string? project, decimal value, string currency = "usd") =>
        new { project_id = project, amount = new { value, currency } };
    private static HttpResponseMessage CatalogPage(object[] data, string? last = null) =>
        Response(JsonSerializer.Serialize(new { data, has_more = last is not null, last_id = last }));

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
            Assert.Contains("start=2026-03-16&end=2026-03-29", request.RequestUri.Query);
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
        Assert.False(data.FourteenDayHistoryComplete);
        Assert.Equal(14, data.FourteenDayHistory.Length);
        Assert.Equal(new DateOnly(2026, 3, 16), data.FourteenDayHistory[0].Date);
        Assert.Null(data.FourteenDayHistory[0].Seconds);
        Assert.Equal(120.5m, data.FourteenDayHistory[^2].Seconds);
        Assert.Equal(new DateOnly(2026, 3, 29), data.FourteenDayHistory[^1].Date);
        Assert.Null(data.FourteenDayHistory[^1].Seconds);
        Assert.Equal(DateTimeOffset.Parse("2026-03-28T22:59:59Z"), data.ReportedThrough);
        Assert.Equal(data.ReportedThrough, reading.ObservedAt);
        Assert.Equal("HomeOps", Assert.Single(data.Projects).Name);
        Assert.Equal("HomeOps", Assert.Single(data.ProjectBreakdown!).Name);
        Assert.False(data.ProjectBreakdownComplete);
        Assert.Equal("Codex CLI", Assert.Single(data.Editors).Name);
        Assert.DoesNotContain(OAuth, JsonSerializer.Serialize(data));
    }

    [Fact]
    public void WakaTimeSeparatesConfirmedZeroAndKeepsExistingWeekScoped()
    {
        var today = new DateOnly(2026, 11, 27);
        var summaries = Enumerable.Range(0, 14).Reverse().Select(index => new
        {
            range = new { date = today.AddDays(index - 13) },
            grand_total = new { total_seconds = index },
            projects = new[] { new { name = index >= 7 ? "Week" : "Older", total_seconds = index } }
        });
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(new { data = summaries }));
        var data = WakaTimeSource.Project(raw.RootElement, today.AddDays(-13), today, LateNovember, OAuth);

        Assert.True(data.FourteenDayHistoryComplete);
        Assert.Equal(Enumerable.Range(0, 14).Select(index => (decimal?)index), data.FourteenDayHistory.Select(day => day.Seconds));
        Assert.Equal(Enumerable.Range(7, 7).Select(index => (decimal?)index), data.Days.Select(day => day.Seconds));
        Assert.Equal(70m, data.SevenDaySeconds);
        Assert.Equal("Week", Assert.Single(data.Projects).Name);
        Assert.True(data.ProjectBreakdownComplete);
        Assert.DoesNotContain("FourteenDayHistory", JsonSerializer.Serialize(data));
    }

    [Fact]
    public async Task WakaTimeOverviewPreservesProjectTailInSameCacheAsLegacy()
    {
        var today = new DateOnly(2026, 11, 27);
        var projects = Enumerable.Range(1, 24).Select(index => new { name = $"Project {index:00}", total_seconds = (decimal)index }).ToArray();
        var summaries = Enumerable.Range(0, 7).Select(offset =>
        {
            var rows = offset == 6 ? projects : offset == 0 ? [new { name = "project 01", total_seconds = .25m }] : [];
            return new
            {
                range = new { date = today.AddDays(offset - 6) },
                grand_total = new { total_seconds = rows.Sum(row => row.total_seconds) + (offset == 6 ? .00000001m : 0m) },
                projects = rows
            };
        });
        using var transport = new TestTransport(_ => Response(JsonSerializer.Serialize(new { data = summaries })));
        var clock = new TestClock(LateNovember);
        var source = new WakaTimeSource(Settings(waka: OAuth), transport, clock);
        using var collector = new OperationsCollector([source], clock, NullLogger<OperationsCollector>.Instance);
        await collector.RefreshAsync(source, CancellationToken.None);

        var legacy = Assert.IsType<WakaTimeData>(collector.Snapshot().Sources["wakaTime"].Data);
        var overview = Assert.IsType<WakaTimeData>(collector.OverviewSnapshot().Sources["wakaTime"].Data);

        Assert.True(legacy.Complete);
        Assert.Equal(20, legacy.Projects.Length);
        var legacyJson = JsonSerializer.Serialize(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("projectBreakdown", legacyJson, StringComparison.OrdinalIgnoreCase);

        Assert.True(overview.ProjectBreakdownComplete);
        var breakdown = Assert.IsType<WakaTimeDuration[]>(overview.ProjectBreakdown);
        Assert.Equal(25, breakdown.Length);
        Assert.Equal(300.25m, breakdown.Sum(row => row.Seconds));
        Assert.Equal(10.25m, breakdown.Skip(20).Sum(row => row.Seconds));
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData("""[{"name":"HomeOps","total_seconds":7}]""", true)]
    [InlineData("""[{"name":"HomeOps","total_seconds":7},{"name":"Unsafe/Path","total_seconds":13}]""", true)]
    [InlineData("null", false)]
    public void WakaTimeFlagsIncompleteProjectCoverageWithoutInventingTime(string projects, bool haveSafeProject)
    {
        var today = new DateOnly(2026, 11, 27);
        using var summaries = JsonDocument.Parse($$"""
            {"data":[{"range":{"date":"2026-11-27"},"grand_total":{"total_seconds":20},"projects":{{projects}}}]}
            """);
        var data = WakaTimeSource.Project(summaries.RootElement, today, today, LateNovember, OAuth);

        Assert.True(data.Complete);
        Assert.False(data.ProjectBreakdownComplete);
        Assert.Equal(haveSafeProject ? 7m : 0m, data.ProjectBreakdown!.Sum(row => row.Seconds));
        Assert.DoesNotContain("Unsafe/Path", JsonSerializer.Serialize(data));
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
        await Assert.ThrowsAsync<OperationsDeferredException>(() => source.ReadAsync(default));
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
