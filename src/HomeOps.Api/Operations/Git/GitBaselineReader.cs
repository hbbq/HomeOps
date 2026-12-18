using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomeOps.Api.History.Baselines;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Git;

internal sealed class GitBaselineReader(IOptions<OperationsOptions> settings, IWebHostEnvironment environment) : IDisposable
{
    private const int MaxRepositories = 128;
    private const int MaxTips = 250;
    private const int MaxCommits = 2500;
    private const string QueryLimit = "gitQueryLimit";
    private const string RepositoryUnavailable = "gitRepositoryUnavailable";
    private readonly GitLocalOptions options = settings.Value.GitLocal;
    private readonly SemaphoreSlim scanLock = new(1);
    private Cache? cache;

    public async Task<UsageSnapshot> LoadAsync(DateTimeOffset asOf, DateTimeOffset now, CancellationToken ct)
    {
        if (!options.Enabled) return Missing("gitDisabled");
        var utc = asOf.UtcDateTime;
        var hour = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        await scanLock.WaitAsync(ct);
        try
        {
            if (cache is { } recent && recent.Hour == hour && now >= recent.ObservedAt &&
                now - recent.ObservedAt < TimeSpan.FromSeconds(30))
                return recent.Snapshot;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 15)));
            UsageSnapshot snapshot;
            try
            {
                snapshot = await ScanAsync(hour, now, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                snapshot = Missing(QueryLimit);
            }
            cache = new(hour, now, snapshot);
            return snapshot;
        }
        finally
        {
            scanLock.Release();
        }
    }

    private async Task<UsageSnapshot> ScanAsync(DateTimeOffset hour, DateTimeOffset observedAt, CancellationToken ct)
    {
        var root = LocalGitInventory.FullPath(options.WorkspacePath, environment.ContentRootPath);
        if (root is null) return Missing("gitWorkspaceUnavailable");
        root = Path.TrimEndingDirectorySeparator(root);

        string[] paths;
        try
        {
            paths = Directory.EnumerateDirectories(root).Where(LocalGitInventory.IsCheckout)
                .Order(LocalGitInventory.PathComparer).Take(MaxRepositories + 1).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Missing("gitWorkspaceUnavailable");
        }

        var reasons = new List<string>();
        if (paths.Length > MaxRepositories) reasons.Add(QueryLimit);
        var registry = LocalGitInventory.FullPath(options.AgentRegistryPath, root);
        if (registry is not null && LocalGitInventory.Registrations(registry, root).Any(entry =>
                entry.Enabled != false && entry.Path is { } path &&
                LocalGitInventory.PathComparer.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), root) &&
                !paths.Contains(Path.TrimEndingDirectorySeparator(path), LocalGitInventory.PathComparer)))
            reasons.Add("gitRepositoryMissing");
        if (paths.Length == 0) return Missing(reasons.FirstOrDefault() ?? "gitRepositoriesMissing");

        // The extra day covers the oldest matched local window, including a change of UTC offset.
        var earliest = hour.AddDays(-85);
        var end = hour.AddHours(1);
        var watermark = observedAt < end ? observedAt : end;
        var git = new GitCommand(options.GitExecutable, options.CommandTimeoutSeconds);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        var checkouts = new Checkout[Math.Min(MaxRepositories, paths.Length)];
        await Parallel.ForEachAsync(Enumerable.Range(0, checkouts.Length), parallel, async (i, token) =>
        {
            var path = paths[i];
            var result = await git.RunAsync(path, token, "rev-parse", "--path-format=absolute", "--git-common-dir", "--is-shallow-repository");
            var fields = Lines(result.Output);
            var common = fields.Length == 2 && (fields[1] is "true" or "false") && Path.IsPathFullyQualified(fields[0])
                ? LocalGitInventory.FullPath(fields[0], path) : null;
            checkouts[i] = new(path, common, fields.ElementAtOrDefault(1) == "true",
                common is null ? Failure(result) : null);
        });
        reasons.AddRange(checkouts.Select(row => row.Exclusion).OfType<string>());
        var repositories = checkouts.Where(row => row.Common is not null)
            .DistinctBy(row => row.Common!, LocalGitInventory.PathComparer).ToArray();
        var histories = new RepositoryHistory[repositories.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, repositories.Length), parallel, async (i, token) =>
        {
            histories[i] = await ReadRepositoryAsync(git, repositories[i], earliest, end, token);
        });
        reasons.AddRange(histories.Select(row => row.Exclusion).OfType<string>());
        var distinctReasons = reasons.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var timestamps = histories.SelectMany(row => row.Commits).DistinctBy(row => row.Hash, StringComparer.Ordinal)
            .Select(row => row.At).Order().ToArray();
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            repositories.Select((row, i) => $"{LocalGitInventory.Identity(row.Common!)}:{histories[i].Tips}")
                .Concat(distinctReasons)))));
        return new(earliest, watermark, revision, distinctReasons, (start, stop) =>
            new UsageWindow(LowerBound(timestamps, stop) - LowerBound(timestamps, start), 0,
                start < earliest ? "prehistory" : stop > watermark ? "stale" : distinctReasons.FirstOrDefault()));
    }

    private static async Task<RepositoryHistory> ReadRepositoryAsync(GitCommand git, Checkout repo,
        DateTimeOffset earliest, DateTimeOffset end, CancellationToken ct)
    {
        if (repo.Shallow) return new("", [], "gitShallowHistory");

        var config = await git.RunAsync(repo.Path, ct, "config", "--null", "--get-regexp",
            "^(remote\\..*\\.promisor|extensions\\.partialclone)$");
        if (config.Output is null && config.ExitCode != 1) return new("", [], Failure(config));
        if (LocalGitInventory.Config(config.Output).PartialClone) return new("", [], "gitPartialClone");

        var refs = await git.RunAsync(repo.Path, ct, "for-each-ref", "--format=%(objectname)", "refs/heads");
        if (refs.Output is null) return new("", [], Failure(refs));
        var branches = Lines(refs.Output);
        if (!branches.All(LocalGitInventory.IsHash)) return new("", [], RepositoryUnavailable);

        var trees = await git.RunAsync(repo.Path, ct, "worktree", "list", "--porcelain", "-z");
        if (trees.Output is null) return new("", [], Failure(trees));
        var worktrees = LocalGitInventory.Worktrees(trees.Output);
        if (worktrees.Count == 0) return new("", [], RepositoryUnavailable);
        var tips = branches.Concat(worktrees.Where(row => !row.Prunable && !row.Bare && row.Branch is null)
                .Select(row => row.Tip).OfType<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxTips + 1).ToArray();
        if (tips.Length > MaxTips) return new("", [], QueryLimit);
        if (tips.Length == 0) return new("", [], null);

        var signature = string.Join(',', tips);
        var result = await git.RunAsync(repo.Path, ct, ["rev-list", "--no-commit-header", "--format=%H%x09%ct",
            $"--since-as-filter={earliest.ToString("O", CultureInfo.InvariantCulture)}",
            $"--until={end.ToString("O", CultureInfo.InvariantCulture)}", $"--max-count={MaxCommits + 1}", ..tips, "--"]);
        if (result.Output is null) return new(signature, [], Failure(result));
        var lines = Lines(result.Output);
        var rows = new List<Commit>(Math.Min(lines.Length, MaxCommits));
        foreach (var line in lines.Take(MaxCommits))
        {
            var fields = line.Split('\t');
            if (fields.Length != 2 || !LocalGitInventory.IsHash(fields[0]) || LocalGitInventory.Epoch(fields[1]) is not { } at)
                return new(signature, [], RepositoryUnavailable);
            if (at >= earliest && at < end) rows.Add(new(fields[0], at));
        }
        return new(signature, rows.ToArray(), lines.Length > MaxCommits ? QueryLimit : null);
    }

    private static int LowerBound(DateTimeOffset[] sorted, DateTimeOffset time)
    {
        var low = 0;
        var high = sorted.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (sorted[middle] < time) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static string[] Lines(string? output) =>
        (output ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private static string Failure(GitResult result) => result.Error == "limited" ? QueryLimit : RepositoryUnavailable;

    private static UsageSnapshot Missing(string reason) => new(null, null, reason, [reason], (_, _) => new(0, 0, reason));

    public void Dispose() => scanLock.Dispose();

    private sealed record Checkout(string Path, string? Common, bool Shallow, string? Exclusion);
    private sealed record Commit(string Hash, DateTimeOffset At);
    private sealed record RepositoryHistory(string Tips, Commit[] Commits, string? Exclusion);
    private sealed record Cache(DateTimeOffset Hour, DateTimeOffset ObservedAt, UsageSnapshot Snapshot);
}
