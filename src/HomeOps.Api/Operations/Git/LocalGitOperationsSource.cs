using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class GitLocalOptions : OperationsSourceOptions
{
    public string WorkspacePath { get; set; } = "../../..";
    public string AgentWorkPath { get; set; } = "D:/SC/AgentWork";
    public string AgentRegistryPath { get; set; } = "AgentController/config/repos.json";
    public string GitExecutable { get; set; } = "git";
    public string CheckpointPath { get; set; } = "App_Data/operations/git-local-v1.json";
    public string[] ExcludeCommitPaths { get; set; } =
        ["**/bin/**", "**/obj/**", "**/node_modules/**", "**/package-lock.json", "**/vendor/**", "**/dist/**"];
    public int CommandTimeoutSeconds { get; set; } = 5;
}

internal sealed class LocalGitOperationsSource(IOptions<OperationsOptions> settings, IWebHostEnvironment environment,
    TimeProvider clock, ILogger<LocalGitOperationsSource> log) : IOperationsSource
{
    private const string FilterConfigPattern = @"^filter\..*\.(clean|smudge|process|required)$";
    private readonly GitLocalOptions options = settings.Value.GitLocal;
    private readonly LocalGitCheckpoint checkpoint = new(settings.Value.GitLocal.CheckpointPath, environment.ContentRootPath, log);
    private readonly Dictionary<string, LocalGitConflict> observedConflicts = new(StringComparer.Ordinal);
    private IReadOnlyList<GitHubTarget> githubTargets = [];
    private IReadOnlyDictionary<string, LocalGitComparisonEvidence> comparison = new Dictionary<string, LocalGitComparisonEvidence>(StringComparer.OrdinalIgnoreCase);

    public string Key => "gitLocal";
    public OperationsSourceOptions Options => options;
    internal IReadOnlyList<GitHubTarget> GitHubTargets => Volatile.Read(ref githubTargets);
    internal IReadOnlyDictionary<string, LocalGitComparisonEvidence> ComparisonEvidence => Volatile.Read(ref comparison);

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var now = clock.GetUtcNow();
        var today = LocalGitHistory.LocalDate(now);
        var root = Path.GetFullPath(options.WorkspacePath, environment.ContentRootPath);
        var directory = LocalGitInventory.FullPath(options.AgentRegistryPath, root);
        var registrations = directory is null ? [] : LocalGitInventory.Registrations(directory, root);
        var configuredWorkroots = registrations.Select(row => row.WorktreeRoot)
            .Append(LocalGitInventory.FullPath(options.AgentWorkPath, root)).OfType<string>().Distinct(LocalGitInventory.PathComparer).ToArray();
        var candidates = Directory.EnumerateDirectories(root).Where(LocalGitInventory.IsCheckout)
            .Order(LocalGitInventory.PathComparer).Take(129).ToArray();
        var git = new GitCommand(options.GitExecutable, options.CommandTimeoutSeconds);
        var state = checkpoint.Load();
        var inventory = new LocalGitRepositoryEvidence[candidates.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };

        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length), parallel, async (i, token) =>
        {
            var path = candidates[i];
            var name = LocalGitInventory.SafeName(Path.GetFileName(path)) ?? "Repository";
            var gitDirectory = await git.RunAsync(path, token, "rev-parse", "--path-format=absolute", "--git-common-dir");
            if (gitDirectory.Output is not { } common || !Path.IsPathFullyQualified(common.TrimEnd('\r', '\n')))
            {
                inventory[i] = new(path, name, LocalGitInventory.Identity(path), gitDirectory.Error ?? "unknown");
                return;
            }

            var identity = LocalGitInventory.Identity(Path.GetFullPath(common.TrimEnd('\r', '\n')));
            inventory[i] = new(path, name, identity, "available");
        });

        var active = inventory.GroupBy(repo => repo.Id, StringComparer.Ordinal)
            .Select(group => group.First()).OrderBy(repo => repo.Name, StringComparer.OrdinalIgnoreCase).Take(128).ToArray();
        var sources = new LocalGitRepositorySnapshot[active.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, active.Length), parallel, async (i, token) =>
        {
            var repository = active[i];
            sources[i] = await ReadRepositoryAsync(git, repository, today, state.Histories.GetValueOrDefault(repository.Id), token);
        });

        var remoteNames = sources.Where(source => source.GitHubRepository is not null)
            .Select(source => new GitHubTarget(source.GitHubRepository!, source.Repository.Name))
            .Concat(registrations.Select(source => new GitHubTarget(source.Repository, source.Project)))
            .DistinctBy(row => row.Repository, StringComparer.OrdinalIgnoreCase).ToArray();
        Volatile.Write(ref githubTargets, remoteNames);

        var expectedTrees = sources.SelectMany((source, index) =>
            source.Worktrees.Where(tree => !tree.Bare && !tree.Prunable).Take(128).Select(tree =>
                (index, tree, kind: Kind(source, tree.Path, configuredWorkroots)))).Take(512).ToArray();
        var snapshots = new LocalGitWorktreeObservation[expectedTrees.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, expectedTrees.Length), parallel, async (i, token) =>
        {
            var (index, tree, kind) = expectedTrees[i];
            var repo = sources[index];
            IReadOnlyList<string> overrides = repo.GitConfig;
            if (repo.WorktreeConfig && !LocalGitInventory.PathComparer.Equals(tree.Path, repo.Repository.Path))
            {
                var filter = await git.RunAsync(tree.Path, token, "config", "--null", "--get-regexp", FilterConfigPattern);
                if (filter.Output is null && filter.ExitCode != 1)
                {
                    snapshots[i] = LocalGitWorktree.Unavailable(tree, kind, filter.Error ?? "unknown");
                    return;
                }
                overrides = FilterOverrides(filter.Output);
            }

            snapshots[i] = await LocalGitWorktree.ReadAsync(git, tree, kind, overrides, now, token);
        });

        var knownByRepo = expectedTrees.Select((tree, index) => (tree.index, snapshot: snapshots[index]))
            .ToLookup(item => item.index, item => item.snapshot);
        var results = new List<LocalGitRepositoryData>();
        var history = new Dictionary<string, LocalGitCommitHistory>(StringComparer.Ordinal);
        var dirty = new Dictionary<string, LocalGitDirty>(StringComparer.Ordinal);
        var links = new Dictionary<string, LocalGitComparisonEvidence>(StringComparer.OrdinalIgnoreCase);
        var events = new List<OperationsEvent>();
        for (var i = 0; i < sources.Length; i++)
        {
            var repo = sources[i];
            var taskWorktrees = knownByRepo[i].ToArray();
            var rows = new List<LocalGitWorktreeData>();
            foreach (var item in taskWorktrees)
            {
                var worktree = item.Data;
                if (worktree.Status == "dirty")
                {
                    var since = RememberDirty(worktree.Id);
                    worktree = worktree with { DirtySince = since };
                }

                ObserveConflict(repo.Repository.Name, worktree, now, events);
                rows.Add(worktree);
            }

            var expected = repo.Worktrees.Count(tree => !tree.Bare && !tree.Prunable);
            var available = taskWorktrees.Where(item => item.Status is not null).Select(item => item.Status!).ToArray();
            var workspaceKnown = repo.WorktreeInventoryComplete && rows.Count == expected && available.Length == expected;
            var knownStatuses = available.Length > 0;
            var anyDirty = rows.Any(row => row.Status == "dirty");
            var primary = rows.FirstOrDefault(row => row.Kind == "primary");
            var localHistory = repo.History;
            if (localHistory is not null) history[repo.Repository.Id] = localHistory;
            var days = localHistory is null ? [] : LocalGitHistory.Days(localHistory, today, now, repo.Default.LocalTip is not null);
            var lasted = localHistory?.Commits.Where(commit => commit.At <= now).OrderByDescending(commit => commit.At).FirstOrDefault();
            var latestRef = repo.Refs.Where(item => item.Name.StartsWith("refs/heads/", StringComparison.Ordinal) && item.CommitAt <= now)
                .OrderByDescending(item => item.CommitAt).FirstOrDefault();
            var latestTime = lasted is null || latestRef?.CommitAt > lasted.At ? latestRef?.CommitAt : lasted.At;
            var latestHash = lasted is null || latestRef?.CommitAt > lasted.At ? latestRef?.Hash : lasted.Hash;

            results.Add(new(repo.Repository.Id, repo.Repository.Name, repo.Status, repo.GitHubRepository,
                repo.PrimaryRemote, repo.Remotes, LocalGitInventory.PublicBranch(repo.Default.Branch), repo.Default.Evidence,
                registrations.Any(entry => entry.Path is not null && LocalGitInventory.PathComparer.Equals(entry.Path, repo.Repository.Path) ||
                    entry.Repository.Equals(repo.GitHubRepository, StringComparison.OrdinalIgnoreCase)),
                primary?.Branch, primary?.Upstream, primary?.Ahead, primary?.Behind,
                !knownStatuses ? null : anyDirty ? true : workspaceKnown ? false : null,
                KnownCount(available.SelectMany(item => item.Staged.Concat(item.Unstaged).Concat(item.Untracked).Concat(item.Conflicts)), knownStatuses),
                KnownCount(available.SelectMany(item => item.Staged), knownStatuses),
                KnownCount(available.SelectMany(item => item.Unstaged), knownStatuses),
                KnownCount(available.SelectMany(item => item.Untracked), knownStatuses),
                KnownCount(available.SelectMany(item => item.Conflicts), knownStatuses),
                anyDirty ? RememberDirty("repo:" + repo.Repository.Id) : null,
                expected, repo.Worktrees.Count(tree => tree.Prunable), available.Length, workspaceKnown, rows.ToArray(),
                workspaceKnown && rows.All(row => row.LineStatsComplete),
                workspaceKnown ? MergeDiffs(rows.Select(row => row.StagedDiff)) : null,
                workspaceKnown ? MergeDiffs(rows.Select(row => row.UnstagedDiff)) : null,
                workspaceKnown ? MergeDiffs(rows.Select(row => row.TrackedNet)) : null,
                localHistory is not null ? days.Last().Commits : null,
                localHistory is not null ? days.TakeLast(7).Sum(day => day.Commits) : null,
                localHistory is not null ? days.Sum(day => day.Commits) : null,
                localHistory is not null && repo.Default.LocalTip is not null ? days.Sum(day => day.DefaultBranchCommits) : null,
                localHistory is not null && repo.Default.LocalTip is not null ? days.Sum(day => day.Commits - day.DefaultBranchCommits.GetValueOrDefault()) : null,
                localHistory is not null ? days.Count(day => day.Commits > 0) : null,
                latestTime, latestHash, localHistory?.Complete == true, days,
                Branches(repo), Tags(repo, now), repo.GitConfig.Count > 0));

            if (repo.GitHubRepository is { } remote && localHistory is not null)
            {
                links.TryAdd(remote, new(repo.Repository.Name, now, LocalGitInventory.SafeName(repo.Default.Branch),
                    repo.Default.LocalTip, repo.Default.TrackingTip,
                    localHistory.Commits.Where(item => item.At <= now).Select(item => item.Hash).ToHashSet(StringComparer.Ordinal),
                    repo.Default.LocalTip is null ? null : localHistory.DefaultCommits.Where(item => item.At <= now)
                        .Select(item => item.Hash).ToHashSet(StringComparer.Ordinal), localHistory.Complete));
            }
        }

        Volatile.Write(ref comparison, links);
        var usedTrees = snapshots.Select(item => item.Data.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in observedConflicts.Keys.Where(key => !usedTrees.Contains(key)).ToArray()) observedConflicts.Remove(id);
        var knownRepos = results.Count(repo => repo.Dirty is not null || repo.ObservedWorktrees > 0);
        var knownHistory = results.Where(repo => repo.TodayCommits is not null).ToArray();
        var combined = Enumerable.Range(0, 30).Select(i => MergeDays(knownHistory.Select(repo => repo.Days[i]) , today.AddDays(i - 29)))
            .ToArray();
        var dirtyRepoCount = knownRepos == 0 ? (int?)null : results.Count(repo => repo.Dirty == true);
        var dirtyTreeCount = knownRepos == 0 ? (int?)null : snapshots.Count(item => item.Data.Status == "dirty");
        var aheadCount = snapshots.Any(item => item.Data.Ahead is not null)
            ? results.Count(repo => repo.Worktrees.Any(tree => tree.Ahead > 0)) : (int?)null;
        var changed = Sum(results.Select(repo => repo.ChangedFiles));
        var untracked = Sum(results.Select(repo => repo.UntrackedFiles));
        checkpoint.Save(new(history, dirty, LocalGitCheckpoint.Sample(state.Samples, now, dirtyRepoCount, dirtyTreeCount, changed, untracked)));

        var data = new LocalGitDevelopmentData(knownHistory.Length == 0 ? null : combined[^1].Commits,
            knownHistory.Length == 0 ? null : combined.TakeLast(7).Sum(day => day.Commits),
            knownHistory.Length == 0 ? null : combined.Sum(day => day.Commits),
            dirtyRepoCount, dirtyTreeCount, aheadCount, changed, untracked,
                        results.Count > 0 && results.All(repo => repo.LineStatsComplete) && snapshots.All(item => item.Data.TrackedNet is not null),
            MergeDiffs(snapshots.Select(item => item.Data.TrackedNet).Where(diff => diff is not null)),
            snapshots.Count(item => item.Data.TrackedNet is not null),
            snapshots.Count(item => item.Status is not null), results.Sum(repo => repo.WorktreeCount),
            results.Sum(repo => repo.Worktrees.Count(tree => tree.Kind == "agentController")),
            candidates.Length <= 128 && results.All(repo => repo.WorktreeStatusComplete),
            candidates.Length <= 128 && results.All(repo => repo.HistoryComplete),
            git.Commands, snapshots.Count(tree => tree.Data.LineStatsComplete && tree.Data.ChangedFiles > tree.Data.UntrackedFiles),
            watch.ElapsedMilliseconds, results.ToArray(), knownHistory.Length == 0 ? [] : combined,
            registrations.Select(entry => new GitRegisteredProject(entry.Repository, entry.Project, entry.Enabled)).ToArray(), checkpoint.Samples);
        var key = string.Join(';', results.Select(item =>
            $"{item.Id}:{item.ChangedFiles}:{item.ThirtyDayCommits}:{item.LatestCommitId}:{item.Ahead}"));
        return new(data, now, key, Events: events);

        DateTimeOffset RememberDirty(string id)
        {
            var old = state.Dirty.GetValueOrDefault(id);
            var consecutive = old is not null && old.LastObservedAt <= now &&
                now - old.LastObservedAt <= TimeSpan.FromSeconds(Math.Max(10, options.IntervalSeconds) * 3);
            var since = consecutive ? old!.Since : now;
            dirty[id] = new(since, now);
            return since;
        }
    }

    private async Task<LocalGitRepositorySnapshot> ReadRepositoryAsync(GitCommand git, LocalGitRepositoryEvidence repo,
        DateOnly today, LocalGitCommitHistory? cached, CancellationToken token)
    {
        if (repo.Status != "available") return LocalGitRepositorySnapshot.Unavailable(repo);
        var configResult = await git.RunAsync(repo.Path, token, "config", "--null", "--get-regexp",
            "^(remote\\..*\\.(url|promisor)|branch\\..*\\.remote|extensions\\.(partialclone|worktreeconfig)|filter\\..*\\.(clean|smudge|process|required))$");
        if (configResult.Output is null && configResult.ExitCode != 1)
            return LocalGitRepositorySnapshot.Unavailable(repo with { Status = configResult.Error ?? "unavailable" });
        var config = LocalGitInventory.Config(configResult.Output);
        var configOverrides = FilterOverrides(configResult.Output);
        if (config.PartialClone)
            return LocalGitRepositorySnapshot.Unavailable(repo with { Status = "partialClone" });
        var worktreeResult = await git.RunAsync(repo.Path, token, "worktree", "list", "--porcelain", "-z");
        var worktrees = worktreeResult.Output is { } trees ? LocalGitInventory.Worktrees(trees) : [];
        var mainBranch = worktrees.FirstOrDefault()?.Branch?.Replace("refs/heads/", "", StringComparison.Ordinal);
        var configuredRemote = mainBranch is null ? null : config.Upstreams.GetValueOrDefault(mainBranch);
        var remote = configuredRemote is not null && config.Urls.ContainsKey(configuredRemote) ? configuredRemote :
            config.Urls.ContainsKey("origin") ? "origin" : config.Urls.Count == 1 ? config.Urls.Keys.Single() : null;
        var remotes = config.Urls.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new LocalGitRemote(item.Key, item.Value)).ToArray();
        var refResult = await git.RunAsync(repo.Path, token, "for-each-ref",
            "--format=%(refname)%09%(objectname)%09%(symref)%09%(creatordate:unix)%09%(committerdate:unix)%09%(upstream)",
            "refs/heads", "refs/remotes", "refs/tags");
        var refs = refResult.Output is { } output ? LocalGitInventory.Refs(output) : [];
        var gitDefault = LocalGitInventory.Default(refs, remote);
        var tips = refs.Where(item => item.Name.StartsWith("refs/heads/", StringComparison.Ordinal))
            .Select(item => item.Hash).Concat(worktrees.Where(item => !item.Prunable && !item.Bare && item.Branch is null)
                .Select(item => item.Tip).OfType<string>()).Distinct(StringComparer.Ordinal).Take(251).ToArray();
        var observed = refResult.Output is not null && tips.Length <= 250
            ? await LocalGitHistory.ReadAsync(git, repo.Path, tips, gitDefault.LocalTip, today, options.ExcludeCommitPaths, cached, token)
            : null;
        if (observed is not null && (worktreeResult.Output is null || File.Exists(Path.Combine(repo.Path, ".git", "shallow"))))
            observed = observed with { Complete = false };
        return new(repo, "available", remote is null ? null : config.Urls.GetValueOrDefault(remote), remote, remotes, gitDefault,
            worktrees, worktreeResult.Output is not null, refs, observed, configOverrides, config.WorktreeConfig);
    }

    internal static IReadOnlyList<string> FilterOverrides(string? config)
    {
        var drivers = (config ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\n', 2)[0])
            .Where(key => key.StartsWith("filter.", StringComparison.Ordinal) && key.LastIndexOf('.') > "filter.".Length)
            .Select(key => key[..key.LastIndexOf('.')])
            .Distinct(StringComparer.Ordinal).ToArray();
        return drivers.SelectMany(driver => new[] { "-c", $"{driver}.process=", "-c", $"{driver}.clean=",
            "-c", $"{driver}.smudge=", "-c", $"{driver}.required=false" }).ToArray();
    }

    private void ObserveConflict(string project, LocalGitWorktreeData tree, DateTimeOffset now, List<OperationsEvent> events)
    {
        if (tree.ConflictedFiles is null)
        {
            observedConflicts.Remove(tree.Id);
            return;
        }
        var conflicting = tree.ConflictedFiles > 0;
        if (!observedConflicts.TryGetValue(tree.Id, out var last))
        {
            observedConflicts[tree.Id] = new(conflicting, null);
            return;
        }
        if (!conflicting || last.Confirmed)
        {
            observedConflicts[tree.Id] = new(conflicting, null);
            return;
        }
        if (last.Candidate is null)
        {
            observedConflicts[tree.Id] = new(false, now);
            return;
        }

        observedConflicts[tree.Id] = new(true, null);
        events.Add(new OperationsEvent($"git-conflict:{tree.Id}:{last.Candidate.Value.UtcTicks}", "gitLocal", project,
            "gitConflict", null, now, "warning", "Oupplöst Git-konflikt kvarstår", "transition"));
    }

    private static string Kind(LocalGitRepositorySnapshot repo, string path, string[] workroots) =>
        LocalGitInventory.PathComparer.Equals(repo.Worktrees.FirstOrDefault()?.Path, path) ? "primary" :
            workroots.Any(root => LocalGitInventory.IsUnder(path, root)) ? "agentController" : "other";

    private static int? KnownCount(IEnumerable<string> paths, bool known) =>
        known ? paths.Distinct(StringComparer.Ordinal).Count() : null;

    private static int? Sum(IEnumerable<int?> values)
    {
        var rows = values.OfType<int>().ToArray();
        return rows.Length == 0 ? null : rows.Sum();
    }

    private static GitDiffSize? MergeDiffs(IEnumerable<GitDiffSize?> values)
    {
        var rows = values.ToArray();
        return rows.Length == 0 || rows.Any(row => row is null) ? null : new(rows.Sum(row => row!.AddedLines),
            rows.Sum(row => row!.RemovedLines), rows.Sum(row => row!.BinaryFiles), rows.Sum(row => row!.Files));
    }

    private static LocalGitDay MergeDays(IEnumerable<LocalGitDay> values, DateOnly date)
    {
        var rows = values.ToArray();
        return new(date, rows.Sum(day => day.Commits), Sum(rows.Select(day => day.DefaultBranchCommits)),
            rows.Sum(day => day.MergeCommits), rows.All(day => day.LineStatsComplete) ? rows.Sum(day => day.AddedLines) : null,
            rows.All(day => day.LineStatsComplete) ? rows.Sum(day => day.RemovedLines) : null,
            rows.All(day => day.LineStatsComplete) ? rows.Sum(day => day.FileChanges) : null,
            rows.All(day => day.LineStatsComplete) ? rows.Sum(day => day.BinaryFileChanges) : null,
            rows.Length > 0 && rows.All(day => day.LineStatsComplete));
    }

    private static IReadOnlyList<LocalGitBranch> Branches(LocalGitRepositorySnapshot repo) => repo.Refs
        .Where(item => item.Name.StartsWith("refs/heads/", StringComparison.Ordinal))
        .OrderByDescending(item => item.CommitAt).Take(100).Select(item =>
            new LocalGitBranch(LocalGitInventory.PublicBranch(item.Name["refs/heads/".Length..]), item.CommitAt,
                LocalGitInventory.PublicBranch(RemoveRefPrefix(item.Upstream, "refs/remotes/")))).ToArray();

    private static IReadOnlyList<LocalGitTag> Tags(LocalGitRepositorySnapshot repo, DateTimeOffset now) => repo.Refs
        .Where(item => item.Name.StartsWith("refs/tags/", StringComparison.Ordinal) && item.CreatedAt <= now &&
            Version.TryParse(item.Name["refs/tags/".Length..].TrimStart('v'), out _))
        .OrderByDescending(item => item.CreatedAt).Take(8).Select(item =>
            new LocalGitTag(item.Name["refs/tags/".Length..], item.CreatedAt)).ToArray();

    private static string? RemoveRefPrefix(string item, string prefix) =>
        item.StartsWith(prefix, StringComparison.Ordinal) ? item[prefix.Length..] : null;

    private sealed record LocalGitConflict(bool Confirmed, DateTimeOffset? Candidate);
}

internal sealed record LocalGitComparisonEvidence(string Project, DateTimeOffset ObservedAt, string? DefaultBranch,
    string? DefaultTip, string? TrackingTip, IReadOnlySet<string> RecentCommits, IReadOnlySet<string>? DefaultCommits, bool Complete);
internal sealed record LocalGitRepositoryEvidence(string Path, string Name, string Id, string Status);
internal sealed record LocalGitRepositorySnapshot(LocalGitRepositoryEvidence Repository, string Status,
    string? GitHubRepository, string? PrimaryRemote, IReadOnlyList<LocalGitRemote> Remotes, LocalGitDefault Default,
    IReadOnlyList<LocalGitWorktreeLocation> Worktrees, bool WorktreeInventoryComplete, IReadOnlyList<LocalGitRef> Refs,
    LocalGitCommitHistory? History, IReadOnlyList<string> GitConfig, bool WorktreeConfig)
{
    public static LocalGitRepositorySnapshot Unavailable(LocalGitRepositoryEvidence repository) =>
        new(repository, repository.Status, null, null, [], new(null, "unknown", null, null), [], false, [], null, [], false);
}
internal sealed record LocalGitRemote(string Name, string? GitHubRepository);
internal sealed record LocalGitBranch(string? Name, DateTimeOffset? LatestCommitAt, string? Upstream);
internal sealed record LocalGitTag(string Name, DateTimeOffset? ObservedAt);
internal sealed record GitRegisteredProject(string Repository, string Project, bool? Enabled);
internal sealed record LocalGitRepositoryData(string Id, string Name, string Status, string? GitHubRepository,
    string? PrimaryRemote, IReadOnlyList<LocalGitRemote> Remotes, string? DefaultBranch, string DefaultBranchEvidence,
    bool AgentControllerRegistered, string? Branch, string? Upstream, int? Ahead, int? Behind, bool? Dirty,
    int? ChangedFiles, int? StagedFiles, int? UnstagedFiles, int? UntrackedFiles, int? ConflictedFiles,
    DateTimeOffset? DirtySince, int WorktreeCount, int MissingWorktrees, int ObservedWorktrees, bool WorktreeStatusComplete,
    IReadOnlyList<LocalGitWorktreeData> Worktrees, bool LineStatsComplete, GitDiffSize? StagedDiff,
    GitDiffSize? UnstagedDiff, GitDiffSize? TrackedNet, int? TodayCommits, int? SevenDayCommits, int? ThirtyDayCommits,
    int? ThirtyDayDefaultCommits, int? ThirtyDayOtherCommits, int? ActiveDays, DateTimeOffset? LatestCommitAt, string? LatestCommitId,
    bool HistoryComplete, IReadOnlyList<LocalGitDay> Days, IReadOnlyList<LocalGitBranch> Branches,
    IReadOnlyList<LocalGitTag> VersionTags, bool ExternalFiltersDisabled);
internal sealed record LocalGitDevelopmentData(int? TodayCommits, int? SevenDayCommits, int? ThirtyDayCommits,
    int? DirtyRepositories, int? DirtyWorktrees, int? AheadRepositories, int? ChangedFiles, int? UntrackedFiles,
    bool LineStatsComplete, GitDiffSize? TrackedNet, int TrackedNetWorktrees,
    int ObservedWorktrees, int WorktreeCount, int AgentControllerWorktrees, bool WorktreeStatusComplete, bool HistoryComplete,
    int GitCommands, int WorktreesWithLineStats, long CollectionMilliseconds, IReadOnlyList<LocalGitRepositoryData> Repositories,
    IReadOnlyList<LocalGitDay> Days, IReadOnlyList<GitRegisteredProject> RegisteredRepositories, IReadOnlyList<LocalGitSample> WorkspaceHistory);
