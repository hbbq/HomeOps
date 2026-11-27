using System.Globalization;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class GitHubOperationsOptions : OperationsSourceOptions
{
    public string ReadToken { get; set; } = "";
    public string[] Repositories { get; set; } = [];
    public string HistoryPath { get; set; } = "App_Data/operations/github-v1.json";
    public int MaximumPagesPerCollection { get; set; } = 6;
    public int MaximumRequestsPerPoll { get; set; } = 160;
}

internal sealed class GitHubOperationsSource : IOperationsSource
{
    private const string ClientName = "OperationsGitHub";
    private readonly GitHubOperationsOptions _options;
    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _clock;
    private readonly Func<IReadOnlyList<GitHubTarget>> _targets;
    private readonly GitHubRestClient _rest;
    private readonly GitHubRepositoryReader _reader;
    private IReadOnlyList<GitHubRepositoryTelemetry> _latest = [];
    private int _nextRepository;
    private readonly bool _awaitInventory;
    private readonly GitHubSnapshotStore _store;
    private bool _loaded;

    public GitHubOperationsSource(IOptions<OperationsOptions> options, IHttpClientFactory clients, TimeProvider clock,
        LocalGitOperationsSource local, IWebHostEnvironment environment)
        : this(options.Value.GitHub, clients, clock, () => local.GitHubTargets, environment.ContentRootPath)
    {
        _awaitInventory = true;
    }

    internal GitHubOperationsSource(GitHubOperationsOptions options, IHttpClientFactory clients, TimeProvider clock,
        Func<IReadOnlyList<GitHubTarget>> targets, string? contentRoot = null)
    {
        _options = options;
        _clients = clients;
        _clock = clock;
        _targets = targets;
        _rest = new(clock);
        _reader = new(_rest);
        _store = new(options.HistoryPath, contentRoot);
    }

    public string Key => "gitHub";
    public OperationsSourceOptions Options => _options;
    internal IReadOnlyList<GitHubRepositoryTelemetry> LatestRepositories => Volatile.Read(ref _latest);

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var token = _options.ReadToken?.Trim();
        if (string.IsNullOrEmpty(token))
        {
            Volatile.Write(ref _latest, []);
            return new(null, null, NotConfigured: true);
        }
        if (token.Length > 512 || token.Any(character => !char.IsAsciiLetterOrDigit(character) &&
            character is not ('_' or '-')))
        {
            throw new InvalidDataException("The configured GitHub credential has an invalid format.");
        }

        if (_rest.RetryAt != null) throw new OperationsDeferredException();
        var discovered = _targets();
        if (_awaitInventory && (_options.Repositories is null || _options.Repositories.Length == 0))
        {
            // The sources start concurrently. Allow the first local inventory to supply targets.
            for (var attempt = 0; discovered.Count == 0 && attempt < 15; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, cancellationToken);
                discovered = _targets();
            }
        }
        var now = _clock.GetUtcNow();
        var started = _clock.GetTimestamp();
        var window = new GitHubCalendarWindow(now);
        var targets = discovered.Concat((_options.Repositories ?? []).OfType<string>().Select(repository =>
                new GitHubTarget(repository.Trim(), repository.Trim().Split('/').Last())))
            .Where(target => GitHubNames.ValidRepository(target.Repository))
            .DistinctBy(target => target.Repository, StringComparer.OrdinalIgnoreCase).Take(64)
            .Select(target => target with
            {
                Project = TelemetryHttp.DisplayName(target.Project, token) ?? target.Repository.Split('/').Last()
            }).ToArray();

        if (targets.Length == 0)
        {
            Volatile.Write(ref _latest, []);
            return new(null, null);
        }

        var baselines = _loaded ? LatestRepositories : _store.Read(now, token);
        var old = baselines.ToDictionary(repo => repo.Repository, StringComparer.OrdinalIgnoreCase);
        _loaded = true;
        using var client = _clients.CreateClient(ClientName);
        _rest.BeginCycle(Math.Clamp(_options.MaximumRequestsPerPoll, 1, 500));
        var pageLimit = Math.Clamp(_options.MaximumPagesPerCollection, 1, 10);
        var results = new List<GitHubRepositoryTelemetry>(targets.Length);
        var first = _nextRepository % targets.Length;
        var nextRepository = 0;
        for (var offset = 0; offset < targets.Length; offset++)
        {
            var index = (first + offset) % targets.Length;
            var target = targets[index];
            var current = await _reader.ReadAsync(client, token, target, window, now, pageLimit, cancellationToken);
            if (current.Status == "requestBudget" && nextRepository == 0)
            {
                nextRepository = index + 1;
            }

            if (current.LastSuccessAt is not null)
            {
                current = current with { LastSuccessAt = _clock.GetUtcNow() };
            }
            else if (old.GetValueOrDefault(target.Repository) is { } previous &&
                previous.LastSuccessAt >= now.AddDays(-2))
            {
                current = previous with { Status = current.Status, Project = target.Project, Coverage = current.Coverage };
            }
            results.Add(current);
        }
        _nextRepository = nextRepository == 0 ? 0 : nextRepository - 1;

        var ordered = results.OrderBy(repo => repo.Project, StringComparer.OrdinalIgnoreCase)
            .ThenBy(repo => repo.Repository, StringComparer.OrdinalIgnoreCase).ToArray();
        Volatile.Write(ref _latest, ordered);
        _reader.KeepRepositories(ordered.Select(repo => repo.RepositoryId));
        var result = GitHubProjection.Overview(ordered, window, _rest, _clock.GetElapsedTime(started).TotalMilliseconds);
        var observable = result.AvailableRepositories > 0;
        if (observable)
        {
            _store.Write(ordered);
        }
        var observation = ordered.Select(repo => repo.LastSuccessAt).Max();
        var events = ordered.Where(repo => repo.Status is "ready" or "partial")
            .SelectMany(repo => Events(repo, old.GetValueOrDefault(repo.Repository), now))
            .OrderByDescending(item => item.SourceTime ?? item.ObservedAt).Take(30).ToArray();
        var key = string.Join('|', ordered.Select(repo =>
            $"{repo.Repository}:{repo.Status}:{repo.DefaultTipSha}:{repo.OpenIssues}:{repo.OpenPullRequests}:" +
            $"{repo.MergedPullRequestsSevenDays}:{repo.LatestReleaseAt:O}:{repo.FailedWorkflowRunsSevenDays}"));
        return new(result, observation, ChangeKey: key, IsStale: !observable, Events: events);
    }

    private static IEnumerable<OperationsEvent> Events(GitHubRepositoryTelemetry current, GitHubRepositoryTelemetry? previous,
        DateTimeOffset now)
    {
        var scope = current.RepositoryId?.ToString(CultureInfo.InvariantCulture) ?? current.Repository;
        foreach (var merge in current.RecentMerges)
        {
            yield return new($"github:pr:{scope}:{merge.Number}", "gitHub", current.Project, "pullRequestMerged",
                merge.MergedAt, now, "info", "En pull request mergades.", "event");
        }

        foreach (var release in current.RecentReleases)
        {
            yield return new($"github:release:{scope}:{release.Id}", "gitHub", current.Project,
                "releasePublished", release.PublishedAt, now, "info",
                release.Prerelease ? "En förhandsrelease publicerades." : "En release publicerades.", "event");
        }

        if (previous?.RepositoryId != current.RepositoryId || previous?.Coverage.Actions != "ok" ||
            current.Coverage.Actions != "ok")
        {
            yield break;
        }

        var baseline = previous.WorkflowStates.ToDictionary(run => run.WorkflowId);
        foreach (var run in current.WorkflowStates)
        {
            var was = baseline.GetValueOrDefault(run.WorkflowId);
            if (was is not null && (run.Conclusion == was.Conclusion || run.UpdatedAt < was.UpdatedAt) ||
                was is null && run.UpdatedAt < previous.LastSuccessAt)
            {
                continue;
            }

            var failed = run.Conclusion == "failure";
            if (failed || was?.Conclusion == "failure")
            {
                var type = failed ? "workflowFailed" : "workflowRecovered";
                yield return new($"github:workflow:{scope}:{run.Id}:{run.UpdatedAt.ToUnixTimeSeconds()}:{type}",
                    "gitHub", current.Project, type, null, now, failed ? "warning" : "info",
                    failed ? "Ett GitHub Actions-flöde misslyckades." : "Ett GitHub Actions-flöde lyckades igen.", "transition");
            }
        }
    }
}
