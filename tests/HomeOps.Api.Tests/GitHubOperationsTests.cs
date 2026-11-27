using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class GitHubOperationsTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string Prior = "2222222222222222222222222222222222222222";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 0, 15, 0, TimeSpan.Zero);
    private static readonly GitHubTarget[] Targets = [new("example/Demo", "Demo")];

    [Fact]
    public async Task BlankCredentialDoesNotCreateClientOrMakeRequests()
    {
        using var transport = new FakeFactory(_ => throw new InvalidOperationException());
        var source = new GitHubOperationsSource(new(), transport, new TestClock(Now), () => Targets);

        var observed = await source.ReadAsync(CancellationToken.None);

        Assert.True(observed.NotConfigured);
        Assert.Equal(0, transport.Clients);
        Assert.Empty(transport.Requests);
        Assert.Empty(source.LatestRepositories);
    }

    [Fact]
    public async Task PollProjectsSafeFieldsAndDeduplicatesPagedCommitIds()
    {
        var clock = new TestClock(Now);
        using var transport = new FakeFactory(Route);
        var source = Source(transport, clock);

        var reading = await source.ReadAsync(CancellationToken.None);

        var data = Assert.IsType<GitHubTelemetry>(reading.Data);
        var repository = Assert.Single(data.Repositories);
        Assert.Equal("ready", repository.Status);
        Assert.Equal("main", repository.DefaultBranch);
        Assert.Equal(Head, repository.DefaultTipSha);
        Assert.Equal(new[] { Head, Prior }, repository.RecentDefaultCommitShas);
        Assert.Equal(1, data.TodayCommits);
        Assert.Equal(2, data.SevenDayCommits);
        Assert.Equal(2, data.ThirtyDayCommits);
        Assert.Equal(1, repository.OpenIssues);
        Assert.Equal(1, repository.OpenPullRequests);
        Assert.Equal(1, repository.CreatedIssuesSevenDays);
        Assert.Equal(1, repository.ClosedIssuesSevenDays);
        Assert.Equal(1, data.MergedPullRequestsSevenDays);
        Assert.Equal(2, repository.MedianMergeLeadHoursThirtyDays);
        Assert.Equal(1, data.FailedWorkflowRunsSevenDays);
        Assert.Equal("v1.2.3", repository.LatestReleaseVersion);
        Assert.Equal(30, repository.Days.Length);
        Assert.Equal(30, data.Weeks.Sum(week => week.CoveredCalendarDays));
        Assert.True(data.Coverage);
        Assert.Equal(17, repository.RepositoryId);
        Assert.Equal(7, Assert.Single(repository.RecentMerges).Number);
        Assert.Contains(reading.Events!, item => item.Id == "github:pr:17:7");
        Assert.Contains(reading.Events!, item => item.Id == "github:release:17:3");
        Assert.DoesNotContain(Assert.IsType<OperationsEvent[]>(reading.Events), item => item.Type == "workflowFailed");
        var api = JsonSerializer.Serialize(data);
        Assert.DoesNotContain("private note", api, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-read-key", api, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(GitHubRepositoryTelemetry.RecentDefaultCommitShas), api, StringComparison.Ordinal);
        Assert.All(transport.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.All(transport.Requests, request => Assert.Equal("api.github.com", request.Address.Host));
        Assert.All(transport.Requests, request => Assert.Equal("2026-03-10", request.ApiVersion));
    }

    [Fact]
    public async Task UnchangedTipSkipsCommitPagesAndConditionalRequestsReuseProjection()
    {
        var clock = new TestClock(Now);
        using var transport = new FakeFactory(request => request.Headers.IfNoneMatch.Count > 0
            ? new(HttpStatusCode.NotModified) : Route(request));
        var source = Source(transport, clock);
        var first = await source.ReadAsync(CancellationToken.None);
        var firstRequestCount = transport.Requests.Count;
        clock.Advance(TimeSpan.FromMinutes(10));

        var next = await source.ReadAsync(CancellationToken.None);

        var data = Assert.IsType<GitHubTelemetry>(next.Data);
        Assert.Equal(2, data.SevenDayCommits);
        Assert.True(data.NotModifiedResponses > 0);
        Assert.DoesNotContain(transport.Requests.Skip(firstRequestCount), call => call.Address.AbsolutePath.EndsWith("/commits"));
        Assert.Equal(first.Events!.Select(item => item.Id), next.Events!.Select(item => item.Id));
        Assert.NotEqual(first.ObservedAt, next.ObservedAt);
    }

    [Theory]
    [InlineData((int)HttpStatusCode.TooManyRequests, "rateLimited", "{\"message\":\"slow down\"}")]
    [InlineData((int)HttpStatusCode.Forbidden, "rateLimited", "{\"message\":\"Secondary rate limit exceeded\"}")]
    [InlineData((int)HttpStatusCode.ServiceUnavailable, "unreachable", "{}")]
    public async Task BackoffStopsAdditionalNetworkCallsUntilRetryAndThenRecovers(int status, string expected, string body)
    {
        var clock = new TestClock(Now);
        var fail = true;
        using var transport = new FakeFactory(request => fail ? Json(body, (HttpStatusCode)status) : Route(request));
        var source = Source(transport, clock);

        var first = await source.ReadAsync(CancellationToken.None);
        await Assert.ThrowsAsync<OperationsDeferredException>(() => source.ReadAsync(CancellationToken.None));

        Assert.True(first.IsStale);
        Assert.Equal(expected, Assert.Single(source.LatestRepositories).Status);
        Assert.Single(transport.Requests);
        Assert.NotNull(Assert.IsType<GitHubTelemetry>(first.Data).RetryAt);
        fail = false;
        clock.Advance(TimeSpan.FromMinutes(2));
        var recovered = await source.ReadAsync(CancellationToken.None);
        Assert.False(recovered.IsStale);
        Assert.Equal(2, Assert.IsType<GitHubTelemetry>(recovered.Data).SevenDayCommits);
    }

    [Fact]
    public async Task MissingPermissionAndPaginationBoundLeaveAffectedMeasuresUnknown()
    {
        var clock = new TestClock(Now);
        using var transport = new FakeFactory(request => request.RequestUri!.AbsolutePath.EndsWith("/actions/runs")
            ? Json("""{"message":"Resource not accessible by personal access token"}""", HttpStatusCode.Forbidden)
            : Route(request));
        var source = new GitHubOperationsSource(new() { ReadToken = "fixture-read-key", MaximumPagesPerCollection = 1 },
            transport, clock, () => Targets);

        var reading = await source.ReadAsync(CancellationToken.None);
        var data = Assert.IsType<GitHubTelemetry>(reading.Data);
        var repo = Assert.Single(data.Repositories);

        Assert.Equal("partial", repo.Status);
        Assert.Equal("pageLimit", repo.Coverage.Commits);
        Assert.Equal("forbidden", repo.Coverage.Actions);
        Assert.Null(data.TodayCommits);
        Assert.Null(data.FailedWorkflowRunsSevenDays);
        Assert.Equal(1, data.MergedPullRequestsSevenDays);
        Assert.False(reading.IsStale);
    }

    [Fact]
    public async Task PaginationNeverFollowsExternalOrDifferentRepositoryLink()
    {
        using var transport = new FakeFactory(_ =>
        {
            var response = Json("[]");
            response.Headers.TryAddWithoutValidation("Link", "<https://example.invalid/path?page=2>; rel=\"next\"");
            return response;
        });
        var rest = new GitHubRestClient(new TestClock(Now));
        rest.BeginCycle(10);
        using var client = transport.CreateClient("fixture");

        var result = await rest.ReadPagesAsync(client, "fixture-read-key", "/repos/example/Demo/commits", 17, 4,
            root => root.EnumerateArray().Select(item => item.Clone()).ToArray(), CancellationToken.None);

        Assert.Equal("invalidPagination", result.Status);
        Assert.Single(transport.Requests);
        Assert.False(GitHubRestClient.AllowedPage(new("https://api.github.com/repos/example/Demo/commits"),
            new("https://api.github.com/repositories/18/commits?page=2"), 17));
    }

    [Fact]
    public async Task TransportOutageKeepsOriginalRepoObservationSeparateFromCurrentTotals()
    {
        var clock = new TestClock(Now);
        var fail = false;
        using var transport = new FakeFactory(request => fail ? throw new HttpRequestException() : Route(request));
        var source = Source(transport, clock);
        await source.ReadAsync(CancellationToken.None);
        fail = true;
        clock.Advance(TimeSpan.FromMinutes(10));

        var read = await source.ReadAsync(CancellationToken.None);
        var view = Assert.IsType<GitHubTelemetry>(read.Data);
        var repository = Assert.Single(view.Repositories);

        Assert.True(read.IsStale);
        Assert.Equal(Now, read.ObservedAt);
        Assert.Equal(Now, repository.LastSuccessAt);
        Assert.Equal("unreachable", repository.Status);
        Assert.Equal("unreachable", repository.Coverage.Commits);
        Assert.Equal(2, repository.SevenDayCommits);
        Assert.Null(view.SevenDayCommits);
    }

    [Theory]
    [InlineData("https://user:pw@github.com/example/Demo")]
    [InlineData("example/Demo/other")]
    [InlineData("example/..")]
    [InlineData("example.git/Demo?token=sensitive")]
    public void InvalidRepositoryTokensAreNotEligible(string path)
    {
        Assert.False(GitHubNames.ValidRepository(path));
    }

    [Fact]
    public async Task SanitizedCheckpointCanRestoreStaleHistoryWithoutRefreshingCredentials()
    {
        var folder = Directory.CreateTempSubdirectory("bq-github-fixture-");
        try
        {
            var clock = new TestClock(Now);
            var options = new GitHubOperationsOptions { ReadToken = "fixture-read-key", HistoryPath = "fixture.json" };
            using var available = new FakeFactory(Route);
            var original = new GitHubOperationsSource(options, available, clock, () => Targets, folder.FullName);
            var previous = Assert.IsType<GitHubTelemetry>((await original.ReadAsync(CancellationToken.None)).Data);
            var saved = File.ReadAllText(Path.Combine(folder.FullName, "fixture.json"));
            Assert.DoesNotContain("private note", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("fixture-read-key", saved, StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(GitHubRepositoryTelemetry.RecentDefaultCommitShas), saved);

            using var offline = new FakeFactory(_ => throw new HttpRequestException());
            clock.Advance(TimeSpan.FromMinutes(10));
            var restarted = new GitHubOperationsSource(options, offline, clock, () => Targets, folder.FullName);
            var restored = await restarted.ReadAsync(CancellationToken.None);

            Assert.True(restored.IsStale);
            Assert.Equal(Now, restored.ObservedAt);
            var repository = Assert.Single(restarted.LatestRepositories);
            Assert.Equal(previous.SevenDayCommits, repository.SevenDayCommits);
            Assert.Empty(repository.RecentDefaultCommitShas);
            Assert.Equal("unreachable", repository.Coverage.Commits);
            options.ReadToken = "";
            var inactive = new GitHubOperationsSource(options, offline, clock, () => Targets, folder.FullName);
            Assert.True((await inactive.ReadAsync(CancellationToken.None)).NotConfigured);
            Assert.Empty(inactive.LatestRepositories);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static GitHubOperationsSource Source(FakeFactory transport, TestClock clock) =>
        new(new GitHubOperationsOptions { ReadToken = "fixture-read-key" }, transport, clock, () => Targets);

    private static HttpResponseMessage Route(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath == "/repos/example/Demo")
        {
            return Json("""{"id":17,"default_branch":"main","private":true,"archived":false,"description":"private note"}""");
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/branches/main"))
        {
            return Json($$$"""{"name":"main","commit":{{{Commit(Head, "2026-11-26T23:10:00Z")}}}}""");
        }
        if (request.RequestUri.AbsolutePath == "/repositories/17/commits")
        {
            return Json($"[{Commit(Head, "2026-11-26T23:10:00Z")},{Commit(Prior, "2026-11-26T22:00:00Z")}]");
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/commits"))
        {
            var response = Json($"[{Commit(Head, "2026-11-26T23:10:00Z")}]");
            response.Headers.TryAddWithoutValidation("Link",
                "<https://api.github.com/repositories/17/commits?page=2>; rel=\"next\"");
            return response;
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/issues"))
        {
            return request.RequestUri.Query.Contains("state=open", StringComparison.Ordinal) ? Json("""
                [
                  {"number":1,"state":"open","created_at":"2026-10-01T00:00:00Z","updated_at":"2026-10-01T00:00:00Z"},
                  {"number":2,"state":"open","created_at":"2026-11-26T00:00:00Z","updated_at":"2026-11-26T00:00:00Z","pull_request":{}}
                ]
                """) : Json("""
                [
                  {"number":2,"state":"open","created_at":"2026-11-26T00:00:00Z","updated_at":"2026-11-26T00:00:00Z","pull_request":{}},
                  {"number":3,"state":"closed","created_at":"2026-11-26T00:00:00Z","updated_at":"2026-11-26T00:00:00Z","closed_at":"2026-11-26T01:00:00Z"}
                ]
                """);
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/pulls"))
        {
            return Json("""
                [
                  {"number":7,"state":"closed","created_at":"2026-11-26T21:00:00Z","updated_at":"2026-11-26T23:00:00Z","closed_at":"2026-11-26T23:00:00Z","merged_at":"2026-11-26T23:00:00Z","body":"private note"}
                ]
                """);
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/releases"))
        {
            return Json("""
                [
                  {"id":3,"draft":false,"prerelease":false,"published_at":"2026-11-26T13:00:00Z","tag_name":"v1.2.3"},
                  {"id":4,"draft":true,"prerelease":false,"published_at":"2026-11-26T19:00:00Z","tag_name":"internal"}
                ]
                """);
        }
        if (request.RequestUri.AbsolutePath.EndsWith("/actions/runs"))
        {
            return Json("""
                {"workflow_runs":[
                  {"id":1,"workflow_id":2,"status":"completed","conclusion":"failure","created_at":"2026-11-26T22:00:00Z","updated_at":"2026-11-26T22:05:00Z"}
                ]}
                """);
        }
        throw new InvalidOperationException("Unexpected fixture request.");
    }

    private static string Commit(string sha, string at) => $$$"""
        {"sha":"{{{sha}}}","commit":{"committer":{"date":"{{{at}}}","email":"fixture@invalid.example"},"message":"private note"}}
        """;

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body), Headers = { ETag = new EntityTagHeaderValue("\"fixture-v1\"") } };

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed record ObservedRequest(HttpMethod Method, Uri Address, string ApiVersion);

    private sealed class FakeFactory(Func<HttpRequestMessage, HttpResponseMessage> route) : HttpMessageHandler, IHttpClientFactory
    {
        public List<ObservedRequest> Requests { get; } = [];
        public int Clients { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Clients++;
            return new(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.Method, request.RequestUri!, request.Headers.GetValues("X-GitHub-Api-Version").Single()));
            return Task.FromResult(route(request));
        }
    }
}
