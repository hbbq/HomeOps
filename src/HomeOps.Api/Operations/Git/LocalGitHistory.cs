using System.Globalization;

namespace HomeOps.Api.Operations;

internal static class LocalGitHistory
{
    private const int MaxCommits = 2500;
    private const int DiffBatch = 32;
    private const int MaxNewDiffs = 320;
    public static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    public static DateOnly LocalDate(DateTimeOffset time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, Stockholm).DateTime);

    public static async Task<LocalGitCommitHistory?> ReadAsync(GitCommand git, string root, string[] tips,
        string? defaultTip, DateOnly today, string[]? excludes, LocalGitCommitHistory? cached,
        CancellationToken cancellationToken)
    {
        var start = today.AddDays(-29);
        var exclusions = (excludes ?? []).Where(pattern => pattern.Length is > 0 and <= 120 &&
            pattern.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '*' or '_' or '-' or '?'))
            .Take(20).Select(pattern => $":(exclude,glob){pattern}").ToArray();
        var filter = string.Join('\n', exclusions);
        var signature = string.Join('\n', tips.Order(StringComparer.Ordinal)) + "\n!" + defaultTip;
        var sameHistory = cached is not null && cached.Signature == signature && cached.DiffFilter == filter &&
            start >= cached.CoverageStart;
        IReadOnlyList<LocalGitCommit> commits;
        IReadOnlyList<LocalGitCommit> defaultCommits;
        bool complete;
        if (sameHistory && cached is not null)
        {
            commits = cached.Commits.Where(item => LocalDate(item.At) >= start).ToArray();
            defaultCommits = cached.DefaultCommits.Where(item => LocalDate(item.At) >= start).ToArray();
            complete = cached.Complete;
        }
        else
        {
            var previousRefs = cached?.Signature.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var oldTips = previousRefs.Where(LocalGitInventory.IsHash).ToArray();
            var oldDefault = previousRefs.LastOrDefault(item => item.StartsWith('!'))?[1..];
            var canContinue = cached is { Complete: true } && start >= cached.CoverageStart;
            var unique = canContinue ? await Extend(tips, oldTips, cached!.Commits) : null;
            unique ??= await List(tips, []);
            if (unique is null) return null;

            var main = defaultTip is null ? (Array.Empty<LocalGitCommit>(), true)
                : tips.Length == 1 && tips[0] == defaultTip ? unique.Value
                : canContinue && oldDefault is not null && LocalGitInventory.IsHash(oldDefault)
                    ? await Extend([defaultTip], [oldDefault], cached!.DefaultCommits) : null;
            main ??= defaultTip is null ? ([], true) : await List([defaultTip], []);
            if (main is null) return null;
            (commits, defaultCommits, complete) = (unique.Value.Rows, main.Value.Item1, unique.Value.Complete && main.Value.Item2);
        }

        var previous = cached is not null && cached.DiffFilter == filter ? cached.Diffs : null;
        var diffs = new Dictionary<string, GitDiffSize>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var commit in commits.Concat(defaultCommits).DistinctBy(item => item.Hash))
        {
            if (commit.Merge) continue;
            if (previous?.TryGetValue(commit.Hash, out var old) == true) diffs.Add(commit.Hash, old);
            else missing.Add(commit.Hash);
        }

        foreach (var batch in missing.Take(MaxNewDiffs).Chunk(DiffBatch))
        {
            var result = await git.RunAsync(root, cancellationToken, ["show", "-z", "--format=%x00%H%x00", "--numstat",
                "--no-renames", "--no-ext-diff", "--no-textconv", "--diff-merges=off", ..batch, "--", ".", ..exclusions]);
            if (result.Output is not { } output) break;
            foreach (var entry in ParseCommitDiffs(output))
                if (batch.Contains(entry.Key, StringComparer.Ordinal)) diffs[entry.Key] = entry.Value;
        }

        return new(signature, filter, start, complete, commits, defaultCommits, diffs);

        async Task<(LocalGitCommit[] Rows, bool Complete)?> Extend(string[] hashes, string[] previousHashes, IReadOnlyList<LocalGitCommit> known)
        {
            if (previousHashes.Length == 0) return null;
            var currentTips = hashes.ToHashSet(StringComparer.Ordinal);
            if (currentTips.SetEquals(previousHashes))
                return (known.Where(item => LocalDate(item.At) >= start).ToArray(), true);

            // Reuse previous reachable history only when every old tip is still reachable.
            // Rebases, deletions and force updates otherwise require a bounded refresh.
            var combinedTips = hashes.Concat(previousHashes).Distinct(StringComparer.Ordinal).Take(251).ToArray();
            if (combinedTips.Length > 250) return null;
            var result = await git.RunAsync(root, cancellationToken, ["merge-base", "--independent", ..combinedTips]);
            var independent = result.Output?.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (independent is not { Length: > 0 } || !independent.All(currentTips.Contains))
                return null;

            var next = await List(hashes, previousHashes);
            if (next is null) return null;
            var recent = known.Where(item => LocalDate(item.At) >= start).Concat(next.Value.Rows)
                .DistinctBy(item => item.Hash).OrderByDescending(item => item.At).ToArray();
            return (recent.Take(MaxCommits).ToArray(), next.Value.Complete && recent.Length <= MaxCommits);
        }

        async Task<(LocalGitCommit[] Rows, bool Complete)?> List(string[] hashes, string[] previousHashes)
        {
            if (hashes.Length == 0) return ([], true);
            var earliestUtc = TimeZoneInfo.ConvertTimeToUtc(start.ToDateTime(TimeOnly.MinValue), Stockholm);
            var timestamp = earliestUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var exclusions = previousHashes.Select(hash => "^" + hash);
            var result = await git.RunAsync(root, cancellationToken, ["log", $"--since-as-filter={timestamp}",
                $"--max-count={MaxCommits + 1}", "--format=%H%x09%ct%x09%P", ..hashes, ..exclusions, "--"]);
            if (result.Output is not { } output) return null;
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var rows = new List<LocalGitCommit>();
            foreach (var line in lines.Take(MaxCommits))
            {
                var fields = line.TrimEnd('\r').Split('\t');
                if (fields.Length != 3 || !LocalGitInventory.IsHash(fields[0]) ||
                    LocalGitInventory.Epoch(fields[1]) is not { } time)
                    return null;
                rows.Add(new(fields[0], time, fields[2].Contains(' ')));
            }
            return (rows.ToArray(), lines.Length <= MaxCommits);
        }
    }

    internal static IReadOnlyDictionary<string, GitDiffSize> ParseCommitDiffs(string output)
    {
        var result = new Dictionary<string, GitDiffSize>(StringComparer.Ordinal);
        string? current = null;
        var size = GitDiffSize.Empty;
        var valid = false;
        foreach (var item in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (LocalGitInventory.IsHash(item))
            {
                Complete();
                current = item;
                size = GitDiffSize.Empty;
                valid = true;
            }
            else if (current is not null && item.TrimStart('\r', '\n') is { Length: > 0 } record)
            {
                if (LocalGitWorktree.ParseNumstat(record) is { } change)
                    size = new(size.AddedLines + change.AddedLines, size.RemovedLines + change.RemovedLines,
                        size.BinaryFiles + change.BinaryFiles, size.Files + change.Files);
                else valid = false;
            }
        }
        Complete();
        return result;

        void Complete()
        {
            if (current is not null && valid) result[current] = size;
        }
    }

    public static IReadOnlyList<LocalGitDay> Days(LocalGitCommitHistory history, DateOnly today, DateTimeOffset now, bool hasDefault)
    {
        var start = today.AddDays(-29);
        var defaults = history.DefaultCommits.Select(item => item.Hash).ToHashSet(StringComparer.Ordinal);
        var byDay = history.Commits.Where(item => item.At <= now).ToLookup(item => LocalDate(item.At));
        return Enumerable.Range(0, 30).Select(offset =>
        {
            var day = start.AddDays(offset);
            var rows = byDay[day].ToArray();
            var changes = rows.Select(item => history.Diffs.GetValueOrDefault(item.Hash)).OfType<GitDiffSize>().ToArray();
            var diffComplete = history.Complete && changes.Length == rows.Count(item => !item.Merge);
            return new LocalGitDay(day, rows.Length, hasDefault ? rows.Count(item => defaults.Contains(item.Hash)) : null,
                rows.Count(item => item.Merge), diffComplete ? changes.Sum(item => item.AddedLines) : null,
                diffComplete ? changes.Sum(item => item.RemovedLines) : null,
                diffComplete ? changes.Sum(item => item.Files) : null,
                diffComplete ? changes.Sum(item => item.BinaryFiles) : null, diffComplete);
        }).ToArray();
    }
}

internal sealed record LocalGitCommit(string Hash, DateTimeOffset At, bool Merge);
internal sealed record LocalGitCommitHistory(string Signature, string DiffFilter, DateOnly CoverageStart, bool Complete,
    IReadOnlyList<LocalGitCommit> Commits, IReadOnlyList<LocalGitCommit> DefaultCommits, Dictionary<string, GitDiffSize> Diffs);
internal sealed record LocalGitDay(DateOnly Date, int Commits, int? DefaultBranchCommits, int MergeCommits,
    long? AddedLines, long? RemovedLines, int? FileChanges, int? BinaryFileChanges, bool LineStatsComplete);
