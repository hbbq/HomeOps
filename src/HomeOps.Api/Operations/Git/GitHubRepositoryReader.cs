using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Operations;

internal sealed class GitHubRepositoryReader(GitHubRestClient rest)
{
    private readonly Dictionary<long, CommitWindow> _commitWindows = new();

    public void KeepRepositories(IEnumerable<long?> ids)
    {
        var retained = ids.OfType<long>().ToHashSet();
        foreach (var id in _commitWindows.Keys.Where(id => !retained.Contains(id)).ToArray())
        {
            _commitWindows.Remove(id);
        }
    }

    public async Task<GitHubRepositoryTelemetry> ReadAsync(HttpClient client, string token, GitHubTarget target,
        GitHubCalendarWindow window, DateTimeOffset now, int pageLimit, CancellationToken cancellationToken)
    {
        var path = $"/repos/{target.Repository}";
        var metadata = await rest.GetAsync(client, token, path, ParseRepository, cancellationToken);
        if (metadata.Data is not { } repo)
        {
            return GitHubRepositoryTelemetry.Unavailable(target, metadata.Status);
        }

        var branchPath = $"{path}/branches/{Uri.EscapeDataString(repo.DefaultBranch)}";
        var branch = await rest.GetAsync(client, token, branchPath, ParseHead, cancellationToken);
        var commits = await ReadCommitsAsync(client, token, path, repo.Id, branch, window, pageLimit,
            cancellationToken);
        var open = await rest.ReadPagesAsync(client, token, $"{path}/issues?state=open&per_page=100",
            repo.Id, pageLimit, ParseIssues, cancellationToken);
        var cutoff = Uri.EscapeDataString(window.Start.AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var issues = await rest.ReadPagesAsync(client, token, $"{path}/issues?state=all&since={cutoff}&per_page=100",
            repo.Id, pageLimit, ParseIssues, cancellationToken);
        var pulls = await rest.ReadPagesAsync(client, token, $"{path}/pulls?state=all&sort=updated&direction=desc&per_page=100",
            repo.Id, pageLimit, ParsePulls, cancellationToken,
            page => page.Length > 0 && page.All(pull => pull.UpdatedAt < window.Start));
        var releases = await rest.ReadPagesAsync(client, token, $"{path}/releases?per_page=100", repo.Id,
            pageLimit, ParseReleases, cancellationToken);
        var created = Uri.EscapeDataString(">=" + window.Start.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var runs = await rest.ReadPagesAsync(client, token, $"{path}/actions/runs?created={created}&per_page=100",
            repo.Id, pageLimit, ParseRuns, cancellationToken);

        if (runs.Items.Count >= 1000)
        {
            runs = runs with { Status = "providerLimit" };
        }

        return GitHubProjection.ForRepository(target, repo, branch, commits, open, issues, pulls, releases, runs, window, now);
    }

    private async Task<GitHubCollection<GitHubCommit>> ReadCommitsAsync(HttpClient client, string token, string path,
        long repoId, GitHubPart<GitHubCommit> branch, GitHubCalendarWindow window, int pageLimit,
        CancellationToken cancellationToken)
    {
        if (branch.Data is not { } head)
        {
            // A branch can be absent during a rename or in an initialized repository with no commits.
            // The metadata/branch API alone cannot distinguish these cases.
            return new([], branch.Status);
        }

        if (_commitWindows.TryGetValue(repoId, out var cached) && cached.Sha == head.Sha && cached.Start == window.Start)
        {
            return cached.Data;
        }

        var since = Uri.EscapeDataString(window.Start.AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        var commits = await rest.ReadPagesAsync(client, token,
            $"{path}/commits?sha={head.Sha}&since={since}&per_page=100",
            repoId, pageLimit, ParseCommits, cancellationToken);
        if (commits.Complete)
        {
            _commitWindows[repoId] = new(head.Sha, window.Start, commits);
        }
        return commits;
    }

    private static GitHubRepo ParseRepository(JsonElement root)
    {
        var branch = TelemetryHttp.String(root, "default_branch");
        if (!GitHubNames.ValidBranch(branch))
        {
            throw new InvalidDataException("Invalid GitHub default branch.");
        }
        return new(Positive(root, "id"), branch!, True(root, "private"), True(root, "archived"));
    }

    private static GitHubCommit ParseHead(JsonElement root) =>
        root.TryGetProperty("commit", out var commit)
            ? ParseCommit(commit) : throw new InvalidDataException("Missing GitHub branch tip.");

    private static GitHubCommit[] ParseCommits(JsonElement root) => Rows(root, ParseCommit);

    private static GitHubCommit ParseCommit(JsonElement root)
    {
        var sha = Sha(root, "sha") ?? throw new InvalidDataException("Invalid GitHub commit identity.");
        if (!root.TryGetProperty("commit", out var commit) || commit.ValueKind != JsonValueKind.Object ||
            !commit.TryGetProperty("committer", out var committer))
        {
            throw new InvalidDataException("Missing GitHub commit data.");
        }
        return new(sha, Time(committer, "date"));
    }

    private static GitHubIssue[] ParseIssues(JsonElement root) => Rows(root, item =>
        new GitHubIssue(Positive(item, "number"), item.TryGetProperty("pull_request", out var pr) &&
            pr.ValueKind == JsonValueKind.Object, State(item), RequiredTime(item, "created_at"),
            Time(item, "closed_at"), RequiredTime(item, "updated_at")));

    private static GitHubPull[] ParsePulls(JsonElement root) => Rows(root, item =>
        new GitHubPull(Positive(item, "number"), State(item), RequiredTime(item, "created_at"),
            Time(item, "closed_at"), Time(item, "merged_at"), RequiredTime(item, "updated_at")));

    private static GitHubRelease[] ParseReleases(JsonElement root) => Rows(root, item =>
        new GitHubRelease(Positive(item, "id"), Time(item, "published_at"), True(item, "draft"),
            True(item, "prerelease"), GitHubNames.VersionTag(TelemetryHttp.String(item, "tag_name"))));

    private static GitHubRun[] ParseRuns(JsonElement root) =>
        Rows(TelemetryHttp.Array(root, "workflow_runs"), item => new GitHubRun(Positive(item, "id"),
            Positive(item, "workflow_id"), RequiredTime(item, "created_at"), RequiredTime(item, "updated_at"),
            TelemetryHttp.String(item, "status") == "completed",
            TelemetryHttp.String(item, "conclusion") switch
            {
                "success" => "success",
                "failure" or "timed_out" or "startup_failure" => "failure",
                _ => "other"
            }));

    private static T[] Rows<T>(JsonElement root, Func<JsonElement, T> map)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 100)
        {
            throw new InvalidDataException("Invalid GitHub result page.");
        }
        return root.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Object ? map(row) :
            throw new InvalidDataException("Invalid GitHub result row.")).ToArray();
    }

    private static bool True(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool State(JsonElement item) =>
        TelemetryHttp.String(item, "state") switch
        {
            "open" => true,
            "closed" => false,
            _ => throw new InvalidDataException("GitHub work state is unavailable.")
        };

    private static long Positive(JsonElement item, string name) =>
        TelemetryHttp.NonNegativeInteger(item, name) is > 0 and var result ? result :
            throw new InvalidDataException("GitHub result is missing an identifier.");

    private static string? Sha(JsonElement item, string name)
    {
        var value = TelemetryHttp.String(item, name);
        return value?.Length is 40 or 64 && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : null;
    }

    private static DateTimeOffset RequiredTime(JsonElement item, string name) =>
        Time(item, name) ?? throw new InvalidDataException("GitHub result is missing a timestamp.");

    private static DateTimeOffset? Time(JsonElement item, string name)
    {
        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (text.EndsWith('Z') && value.TryGetDateTimeOffset(out var timestamp))
            {
                return timestamp;
            }
            throw new InvalidDataException("Invalid GitHub timestamp.");
        }
        return null;
    }

    private sealed record CommitWindow(string Sha, DateTimeOffset Start, GitHubCollection<GitHubCommit> Data);
}

internal static class GitHubNames
{
    public static bool ValidRepository(string? value)
    {
        if (value is null || value.Length > 140)
        {
            return false;
        }

        var parts = value.Split('/');
        return parts.Length == 2 && parts[0].Length is >= 1 and <= 39 && parts[1].Length is >= 1 and <= 100 &&
            parts[0].All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
            parts[1] is not ("." or "..") &&
            parts[1].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
    }

    public static bool ValidBranch(string? value) =>
        value?.Length is >= 1 and <= 180 && !value.Contains("..", StringComparison.Ordinal) &&
        value.Split('/').All(part => part.Length > 0 && part is not "." &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.'));

    public static string? VersionTag(string? value)
    {
        if (value?.Length is not >= 1 or > 32)
        {
            return null;
        }

        var numbers = (value[0] is 'v' or 'V' ? value[1..] : value).Split('.');
        return numbers.Length is >= 2 and <= 4 && numbers.All(part => part.Length > 0 && part.All(char.IsAsciiDigit))
            ? value : null;
    }
}

internal sealed record GitHubRepo(long Id, string DefaultBranch, bool Private, bool Archived);
internal sealed record GitHubCommit(string Sha, DateTimeOffset? CommittedAt);
internal sealed record GitHubIssue(long Number, bool IsPullRequest, bool Open, DateTimeOffset CreatedAt,
    DateTimeOffset? ClosedAt, DateTimeOffset UpdatedAt);
internal sealed record GitHubPull(long Number, bool Open, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt,
    DateTimeOffset? MergedAt, DateTimeOffset UpdatedAt);
internal sealed record GitHubRelease(long Id, DateTimeOffset? PublishedAt, bool Draft, bool Prerelease, string? Version);
internal sealed record GitHubRun(long Id, long WorkflowId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    bool Completed, string Conclusion);
