using System.Text.Json.Serialization;

namespace HomeOps.Api.Operations;

internal sealed class GitHubCalendarWindow(DateTimeOffset now)
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    public DateOnly Today { get; } = Day(now);
    public DateOnly FirstDay => Today.AddDays(-29);
    public DateTimeOffset Start => TimeZoneInfo.ConvertTimeToUtc(FirstDay.ToDateTime(TimeOnly.MinValue), Stockholm);

    public static DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, Stockholm).DateTime);
}

internal static class GitHubProjection
{
    public static GitHubRepositoryTelemetry ForRepository(GitHubTarget target, GitHubRepo repo,
        GitHubPart<GitHubCommit> branch, GitHubCollection<GitHubCommit> commits, GitHubCollection<GitHubIssue> open,
        GitHubCollection<GitHubIssue> issues, GitHubCollection<GitHubPull> pulls,
        GitHubCollection<GitHubRelease> releases, GitHubCollection<GitHubRun> runs,
        GitHubCalendarWindow window, DateTimeOffset now)
    {
        var distinctCommits = commits.Items.DistinctBy(commit => commit.Sha).ToArray();
        var usableCommits = commits.Complete && distinctCommits.All(commit => commit.CommittedAt is not null);
        var coverage = new GitHubRepositoryCoverage(
            commits.Complete && !usableCommits ? "missingTimestamp" : commits.Status,
            open.Status, issues.Status, pulls.Status, releases.Status, runs.Status);
        var openWork = open.Items.DistinctBy(work => work.Number).Where(work => work.Open).ToArray();
        var realIssues = issues.Items.DistinctBy(work => work.Number).Where(work => !work.IsPullRequest).ToArray();
        var pullRequests = pulls.Items.DistinctBy(work => work.Number).ToArray();
        var published = releases.Items.DistinctBy(release => release.Id)
            .Where(release => !release.Draft && release.PublishedAt is not null && release.PublishedAt <= now)
            .OrderByDescending(release => release.PublishedAt).ToArray();
        var actions = runs.Items.DistinctBy(run => run.Id).ToArray();

        var commitDays = Daily(distinctCommits.Select(commit => commit.CommittedAt), window, now);
        var createdIssues = Daily(realIssues.Select(issue => (DateTimeOffset?)issue.CreatedAt), window, now);
        var closedIssues = Daily(realIssues.Where(issue => !issue.Open).Select(issue => issue.ClosedAt), window, now);
        var createdPulls = Daily(pullRequests.Select(pull => (DateTimeOffset?)pull.CreatedAt), window, now);
        var closedPulls = Daily(pullRequests.Where(pull => !pull.Open).Select(pull => pull.ClosedAt), window, now);
        var mergedPulls = Daily(pullRequests.Select(pull => pull.MergedAt), window, now);
        var successes = Daily(actions.Where(run => run.Completed && run.Conclusion == "success").Select(run =>
            (DateTimeOffset?)run.CreatedAt), window, now);
        var failures = Daily(actions.Where(run => run.Completed && run.Conclusion == "failure").Select(run =>
            (DateTimeOffset?)run.CreatedAt), window, now);
        var days = Enumerable.Range(0, 30).Select(offset =>
        {
            var day = window.FirstDay.AddDays(offset);
            return new GitHubDayTelemetry(day, Count(usableCommits, commitDays, day),
                Count(issues.Complete, createdIssues, day), Count(issues.Complete, closedIssues, day),
                Count(pulls.Complete, createdPulls, day), Count(pulls.Complete, closedPulls, day),
                Count(pulls.Complete, mergedPulls, day), Count(runs.Complete, successes, day), Count(runs.Complete, failures, day));
        }).ToArray();

        var mergeRecords = pullRequests.Where(pull => pull.MergedAt >= window.Start && pull.MergedAt <= now)
            .Select(pull => new GitHubMergedPullRequest(pull.Number, pull.CreatedAt, pull.MergedAt!.Value))
            .OrderByDescending(pull => pull.MergedAt).ToArray();
        var leadTimes = mergeRecords.Where(pull => pull.CreatedAt <= pull.MergedAt)
            .Select(pull => (pull.MergedAt - pull.CreatedAt).TotalHours).Order().ToArray();
        double? medianLead = !pulls.Complete || leadTimes.Length == 0 ? null :
            Math.Round((leadTimes[(leadTimes.Length - 1) / 2] + leadTimes[leadTimes.Length / 2]) / 2, 1);

        var latestRelease = releases.Complete ? published.FirstOrDefault() : null;
        var recentStatuses = actions.Where(run => run.Completed && run.UpdatedAt <= now &&
            run.Conclusion is "success" or "failure").GroupBy(run => run.WorkflowId)
            .Select(group => group.OrderByDescending(run => run.UpdatedAt).ThenByDescending(run => run.Id).First()).ToArray();
        var latestSuccess = actions.Where(run => run.Conclusion == "success" && run.Completed && run.UpdatedAt <= now)
            .Select(run => (DateTimeOffset?)run.UpdatedAt).Max();

        return new GitHubRepositoryTelemetry
        {
            Repository = target.Repository,
            Project = target.Project,
            RepositoryId = repo.Id,
            Status = coverage.Complete ? "ready" : "partial",
            Private = repo.Private,
            Archived = repo.Archived,
            DefaultBranch = repo.DefaultBranch,
            DefaultTipSha = branch.Data?.Sha,
            LastCommitAt = branch.Data?.CommittedAt,
            LastSuccessAt = now,
            TodayCommits = days[^1].Commits,
            SevenDayCommits = Window(days, 7, day => day.Commits),
            ThirtyDayCommits = Window(days, 30, day => day.Commits),
            OpenIssues = CountOpen(open.Complete, openWork, false, null),
            OpenPullRequests = CountOpen(open.Complete, openWork, true, null),
            LongOpenIssues = CountOpen(open.Complete, openWork, false, now.AddDays(-30)),
            LongOpenPullRequests = CountOpen(open.Complete, openWork, true, now.AddDays(-30)),
            CreatedIssuesSevenDays = Window(days, 7, day => day.CreatedIssues),
            ClosedIssuesSevenDays = Window(days, 7, day => day.ClosedIssues),
            CreatedPullRequestsSevenDays = Window(days, 7, day => day.CreatedPullRequests),
            ClosedPullRequestsSevenDays = Window(days, 7, day => day.ClosedPullRequests),
            MergedPullRequestsSevenDays = Window(days, 7, day => day.MergedPullRequests),
            MergedPullRequestsThirtyDays = Window(days, 30, day => day.MergedPullRequests),
            MedianMergeLeadHoursThirtyDays = medianLead,
            MergeLeadSamplesThirtyDays = pulls.Complete ? leadTimes.Length : null,
            LatestReleaseAt = latestRelease?.PublishedAt,
            LatestReleaseVersion = latestRelease?.Version,
            LatestReleasePrerelease = latestRelease?.Prerelease,
            LatestSuccessfulWorkflowAt = runs.Complete ? latestSuccess : null,
            FailedWorkflowRunsSevenDays = Window(days, 7, day => day.FailedWorkflowRuns),
            SuccessfulWorkflowRunsSevenDays = Window(days, 7, day => day.SuccessfulWorkflowRuns),
            InProgressWorkflowRuns = runs.Complete ? actions.Count(run => !run.Completed) : null,
            Coverage = coverage,
            Days = days,
            Weeks = Weekly(days),
            RecentMerges = mergeRecords.Take(64).ToArray(),
            RecentDefaultCommitShas = distinctCommits.Where(commit => commit.CommittedAt >= window.Start && commit.CommittedAt <= now)
                .Select(commit => commit.Sha).ToArray(),
            RecentReleases = published.Where(release => release.PublishedAt >= window.Start).Take(24).ToArray(),
            WorkflowStates = recentStatuses
        };
    }

    public static GitHubTelemetry Overview(IReadOnlyList<GitHubRepositoryTelemetry> repositories,
        GitHubCalendarWindow window, GitHubRestClient rest, double elapsedMilliseconds)
    {
        // Stale per-repository rows retain their original observation and do not enter the current totals.
        var current = repositories.Where(repo => repo.Status is "ready" or "partial").ToArray();
        int? Whole(Func<GitHubRepositoryTelemetry, int?> value) =>
            current.Length == repositories.Count ? SumKnown(current.Select(value)) : null;
        var days = Enumerable.Range(0, 30).Select(offset =>
        {
            var date = window.FirstDay.AddDays(offset);
            GitHubDayTelemetry? At(GitHubRepositoryTelemetry repo) =>
                repo.Days.Length == 30 && repo.Days[offset].Date == date ? repo.Days[offset] : null;
            return new GitHubDayTelemetry(date,
                Whole(repo => At(repo)?.Commits), Whole(repo => At(repo)?.CreatedIssues), Whole(repo => At(repo)?.ClosedIssues),
                Whole(repo => At(repo)?.CreatedPullRequests), Whole(repo => At(repo)?.ClosedPullRequests),
                Whole(repo => At(repo)?.MergedPullRequests), Whole(repo => At(repo)?.SuccessfulWorkflowRuns),
                Whole(repo => At(repo)?.FailedWorkflowRuns));
        }).ToArray();
        return new(Whole(repo => repo.TodayCommits), Whole(repo => repo.SevenDayCommits), Whole(repo => repo.ThirtyDayCommits),
            Whole(repo => repo.MergedPullRequestsSevenDays), Whole(repo => repo.FailedWorkflowRunsSevenDays),
            current.Length == repositories.Count && current.All(repo => repo.Coverage.Releases == "ok")
                ? current.Select(repo => repo.LatestReleaseAt).DefaultIfEmpty().Max() : null,
            repositories.Count, current.Length, repositories.Count > 0 && repositories.All(repo => repo.Status == "ready"),
            repositories.ToArray(), days, Weekly(days), rest.RetryAt, rest.Requests, rest.Revalidated,
            Math.Round(elapsedMilliseconds, 1));


    }

    private static GitHubWeekTelemetry[] Weekly(IReadOnlyList<GitHubDayTelemetry> days) => days
        .GroupBy(day => day.Date.AddDays(-(((int)day.Date.DayOfWeek + 6) % 7)))
        .Select(group => new GitHubWeekTelemetry(group.Key, group.Count(), SumKnown(group.Select(day => day.Commits)),
            SumKnown(group.Select(day => day.CreatedIssues)), SumKnown(group.Select(day => day.ClosedIssues)),
            SumKnown(group.Select(day => day.CreatedPullRequests)), SumKnown(group.Select(day => day.ClosedPullRequests)),
            SumKnown(group.Select(day => day.MergedPullRequests)), SumKnown(group.Select(day => day.SuccessfulWorkflowRuns)),
            SumKnown(group.Select(day => day.FailedWorkflowRuns)))).ToArray();

    private static Dictionary<DateOnly, int> Daily(IEnumerable<DateTimeOffset?> times, GitHubCalendarWindow window,
        DateTimeOffset now) => times.Where(time => time >= window.Start && time <= now).Select(time =>
            GitHubCalendarWindow.Day(time!.Value)).GroupBy(day => day).ToDictionary(group => group.Key, group => group.Count());

    private static int? Count(bool complete, Dictionary<DateOnly, int> days, DateOnly date) =>
        complete ? days.GetValueOrDefault(date) : null;

    private static int? CountOpen(bool complete, IEnumerable<GitHubIssue> rows, bool pullRequest, DateTimeOffset? before) =>
        complete ? rows.Count(row => row.IsPullRequest == pullRequest && (before is null || row.CreatedAt < before)) : null;

    private static int? Window(IReadOnlyList<GitHubDayTelemetry> days, int length, Func<GitHubDayTelemetry, int?> value) =>
        SumKnown(days.TakeLast(length).Select(value));

    private static int? SumKnown(IEnumerable<int?> values)
    {
        var known = values.ToArray();
        return known.Length > 0 && known.All(value => value.HasValue) ? known.Sum() : null;
    }
}

internal sealed record GitHubTelemetry(int? TodayCommits, int? SevenDayCommits, int? ThirtyDayCommits,
    int? MergedPullRequestsSevenDays, int? FailedWorkflowRunsSevenDays, DateTimeOffset? LatestReleaseAt,
    int TrackedRepositories, int AvailableRepositories, bool Coverage, GitHubRepositoryTelemetry[] Repositories,
    GitHubDayTelemetry[] Days, GitHubWeekTelemetry[] Weeks, DateTimeOffset? RetryAt,
    int Requests, int NotModifiedResponses, double CollectionMilliseconds);

internal sealed record GitHubRepositoryTelemetry
{
    public required string Repository { get; init; }
    public required string Project { get; init; }
    public required string Status { get; init; }
    public long? RepositoryId { get; init; }
    public bool? Private { get; init; }
    public bool? Archived { get; init; }
    public string? DefaultBranch { get; init; }
    public string? DefaultTipSha { get; init; }
    public DateTimeOffset? LastCommitAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public int? TodayCommits { get; init; }
    public int? SevenDayCommits { get; init; }
    public int? ThirtyDayCommits { get; init; }
    public int? OpenIssues { get; init; }
    public int? OpenPullRequests { get; init; }
    public int? LongOpenIssues { get; init; }
    public int? LongOpenPullRequests { get; init; }
    public int? CreatedIssuesSevenDays { get; init; }
    public int? ClosedIssuesSevenDays { get; init; }
    public int? CreatedPullRequestsSevenDays { get; init; }
    public int? ClosedPullRequestsSevenDays { get; init; }
    public int? MergedPullRequestsSevenDays { get; init; }
    public int? MergedPullRequestsThirtyDays { get; init; }
    public double? MedianMergeLeadHoursThirtyDays { get; init; }
    public int? MergeLeadSamplesThirtyDays { get; init; }
    public DateTimeOffset? LatestReleaseAt { get; init; }
    public string? LatestReleaseVersion { get; init; }
    public bool? LatestReleasePrerelease { get; init; }
    public DateTimeOffset? LatestSuccessfulWorkflowAt { get; init; }
    public int? FailedWorkflowRunsSevenDays { get; init; }
    public int? SuccessfulWorkflowRunsSevenDays { get; init; }
    public int? InProgressWorkflowRuns { get; init; }
    public GitHubRepositoryCoverage Coverage { get; init; } = GitHubRepositoryCoverage.Unavailable("unknown");
    public GitHubDayTelemetry[] Days { get; init; } = [];
    public GitHubWeekTelemetry[] Weeks { get; init; } = [];
    public GitHubMergedPullRequest[] RecentMerges { get; init; } = [];
    [JsonIgnore]
    public string[] RecentDefaultCommitShas { get; init; } = [];
    [JsonIgnore]
    public GitHubRelease[] RecentReleases { get; init; } = [];
    [JsonIgnore]
    public GitHubRun[] WorkflowStates { get; init; } = [];

    public static GitHubRepositoryTelemetry Unavailable(GitHubTarget target, string status) =>
        new() { Repository = target.Repository, Project = target.Project, Status = status,
            Coverage = GitHubRepositoryCoverage.Unavailable(status) };
}

internal sealed record GitHubRepositoryCoverage(string Commits, string OpenWork, string Issues, string PullRequests,
    string Releases, string Actions)
{
    public bool Complete => Commits == "ok" && OpenWork == "ok" && Issues == "ok" &&
        PullRequests == "ok" && Releases == "ok" && Actions == "ok";

    public static GitHubRepositoryCoverage Unavailable(string status) =>
        new(status, status, status, status, status, status);
}

internal sealed record GitHubDayTelemetry(DateOnly Date, int? Commits, int? CreatedIssues, int? ClosedIssues,
    int? CreatedPullRequests, int? ClosedPullRequests, int? MergedPullRequests, int? SuccessfulWorkflowRuns,
    int? FailedWorkflowRuns);
internal sealed record GitHubWeekTelemetry(DateOnly WeekOf, int CoveredCalendarDays, int? Commits, int? CreatedIssues,
    int? ClosedIssues, int? CreatedPullRequests, int? ClosedPullRequests, int? MergedPullRequests, int? SuccessfulWorkflowRuns,
    int? FailedWorkflowRuns);
internal sealed record GitHubMergedPullRequest(long Number, DateTimeOffset CreatedAt, DateTimeOffset MergedAt);
