using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class GitComparisonSource(IOptions<OperationsOptions> settings, TimeProvider clock,
    LocalGitOperationsSource local, GitHubOperationsSource github) : IOperationsSource
{
    private readonly OperationsOptions options = settings.Value;

    public string Key => "gitComparison";
    public OperationsSourceOptions Options => options.GitComparison;

    public Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.GitHub.Enabled || string.IsNullOrWhiteSpace(options.GitHub.ReadToken))
        {
            return Task.FromResult(new OperationsReading(null, null, NotConfigured: true));
        }

        var now = clock.GetUtcNow();
        var localRows = local.ComparisonEvidence;
        var publishedRows = github.LatestRepositories;
        if (localRows.Count == 0 || publishedRows.Count == 0)
        {
            return Task.FromResult(new OperationsReading(null, null));
        }

        var results = publishedRows.Where(repo => localRows.ContainsKey(repo.Repository)).Select(repo =>
        {
            var here = localRows[repo.Repository];
            var localEvidence = new GitComparisonEvidence(here.ObservedAt, here.DefaultBranch, here.DefaultTip,
                here.TrackingTip, here.DefaultCommits?.ToHashSet(StringComparer.OrdinalIgnoreCase), here.Complete);
            var publishedEvidence = new GitComparisonEvidence(repo.Status is "ready" or "partial" ? repo.LastSuccessAt : null,
                repo.DefaultBranch, repo.DefaultTipSha,
                null, repo.RecentDefaultCommitShas.ToHashSet(StringComparer.OrdinalIgnoreCase),
                repo.Coverage.Commits == "ok");
            return Compare(repo.Repository, here.Project, localEvidence, publishedEvidence, now,
                options.GitLocal.StaleAfterSeconds, options.GitHub.StaleAfterSeconds);
        }).ToArray();

        return Task.FromResult(results.Length == 0 ? new OperationsReading(null, null) :
            new OperationsReading(new GitComparisonData(results), now));
    }

    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    internal static GitRepositoryComparison Compare(string repository, string project, GitComparisonEvidence local,
        GitComparisonEvidence published, DateTimeOffset now, int localFreshnessSeconds, int publishedFreshnessSeconds)
    {
        var localFresh = Fresh(local, now, localFreshnessSeconds);
        var publishedFresh = Fresh(published, now, publishedFreshnessSeconds);
        var sameBranch = local.Branch is { Length: > 0 } && string.Equals(local.Branch, published.Branch, StringComparison.Ordinal);
        var comparable = localFresh && publishedFresh && sameBranch;
        var relation = comparable && local.Tip is { } localTip && published.Tip is { } publishedTip
            ? string.Equals(localTip, publishedTip, StringComparison.OrdinalIgnoreCase) ? "sameTip" :
                local.Commits?.Contains(publishedTip) == true ? "localContainsPublishedTip" :
                published.Commits?.Contains(localTip) == true ? "publishedContainsLocalTip" : "differentTips"
            : "unknown";
        var tracking = comparable && local.TrackingTip is { } lastKnown && published.Tip is { } remoteTip
            ? string.Equals(lastKnown, remoteTip, StringComparison.OrdinalIgnoreCase) ? "matchesPublished" : "differsFromPublished"
            : "unknown";

        int? shared = null;
        int? localOutsidePublishedWindow = null;
        int? publishedOutsideLocalWindow = null;
        if (comparable && local.Commits is { } localSet && published.Commits is { } publishedSet)
        {
            shared = localSet.Count(publishedSet.Contains);
            if (local.Complete && published.Complete &&
                CalendarDate(local.ObservedAt!.Value) == CalendarDate(published.ObservedAt!.Value))
            {
                localOutsidePublishedWindow = localSet.Count - shared;
                publishedOutsideLocalWindow = publishedSet.Count - shared;
            }
        }

        return new(repository, project, local.Branch, published.Branch, local.ObservedAt, published.ObservedAt,
            relation, tracking, shared, localOutsidePublishedWindow, publishedOutsideLocalWindow);
    }

    private static bool Fresh(GitComparisonEvidence evidence, DateTimeOffset now, int seconds) =>
        evidence.ObservedAt is { } observed && observed <= now && now - observed <= TimeSpan.FromSeconds(Math.Max(1, seconds));

    private static DateOnly CalendarDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, Stockholm).DateTime);
}

internal sealed record GitComparisonEvidence(DateTimeOffset? ObservedAt, string? Branch, string? Tip, string? TrackingTip,
    IReadOnlySet<string>? Commits, bool Complete);
internal sealed record GitComparisonData(IReadOnlyList<GitRepositoryComparison> Repositories);
internal sealed record GitRepositoryComparison(string Repository, string Project, string? LocalDefaultBranch,
    string? PublishedDefaultBranch, DateTimeOffset? LocalObservedAt, DateTimeOffset? PublishedObservedAt,
    string DefaultTipRelation, string TrackingTipRelation, int? SharedObservedDefaultCommits,
    int? LocalDefaultCommitsOutsidePublishedWindow, int? PublishedDefaultCommitsOutsideLocalWindow);
