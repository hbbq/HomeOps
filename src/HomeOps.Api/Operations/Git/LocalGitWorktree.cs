using System.Globalization;

namespace HomeOps.Api.Operations;

internal static class LocalGitWorktree
{
    private static readonly string[] Diff = ["diff", "--numstat", "-z", "--no-renames", "--no-ext-diff", "--no-textconv", "--ignore-submodules=all"];

    public static async Task<LocalGitWorktreeObservation> ReadAsync(GitCommand git, LocalGitWorktreeLocation tree,
        string kind, IReadOnlyList<string> gitConfig, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        var baseRow = Unavailable(tree, kind, "unknown").Data;
        if (tree.Prunable || tree.Bare || !Directory.Exists(tree.Path))
            return new(baseRow with { Status = tree.Bare ? "bare" : "missing" }, null);

        var gitDirectory = MetadataDirectory(tree.Path);
        var result = await git.RunAsync(tree.Path, cancellationToken,
            [..gitConfig, "status", "--porcelain=v2", "--branch", "--untracked-files=all", "--ignore-submodules=all", "--no-renames", "-z"]);
        if (result.Output is not { } output)
            return new(baseRow with { Status = result.Error ?? "unknown" }, null);

        var status = ParseStatus(output);
        if (!status.Valid) return new(baseRow with { Status = "unknown" }, null);

        var tracked = status.Staged.Concat(status.Unstaged).Concat(status.Conflicts).Distinct(StringComparer.Ordinal).Count();
        var changed = status.Staged.Concat(status.Unstaged).Concat(status.Conflicts).Concat(status.Untracked)
            .Distinct(StringComparer.Ordinal).Count();
        var merge = Operation(gitDirectory);
        var staged = status.Staged.Count == 0 ? GitDiffSize.Empty : null;
        var unstaged = status.Unstaged.Count == 0 ? GitDiffSize.Empty : null;
        var net = status.Tip is not null && tracked == 0 ? GitDiffSize.Empty : null;

        var lineStatus = "complete";
        if (tracked > 0 && tracked <= 200 && status.Conflicts.Count == 0)
        {
            var before = IndexStamp(gitDirectory);
            if (status.Staged.Count != 0) staged = await Numstat(["--cached"]);
            if (status.Unstaged.Count != 0) unstaged = await Numstat([]);
            if (status.Tip is not null) net = await Numstat([status.Tip]);
            if (before is null || before != IndexStamp(gitDirectory))
            {
                (staged, unstaged, net) = (null, null, null);
                lineStatus = before is null ? "indexUnknown" : "indexChanged";
            }
            else if (staged is null || unstaged is null || status.Tip is not null && net is null)
            {
                lineStatus = "diffUnavailable";
            }
        }
        else if (status.Conflicts.Count != 0)
        {
            (staged, unstaged, net) = (null, null, null);
            lineStatus = "conflicts";
        }
        else if (tracked > 200)
        {
            lineStatus = "limited";
        }

        if (lineStatus == "complete" && status.Tip is null) lineStatus = "noHead";

        var row = new LocalGitWorktreeData(baseRow.Id, kind, changed == 0 ? "clean" : "dirty",
            LocalGitInventory.PublicBranch(status.Branch), status.Detached, LocalGitInventory.PublicBranch(status.Upstream),
            status.Upstream is null ? "noUpstream" : status.Ahead is not null && status.Behind is not null
                ? "localTracking" : "unknown",
            status.Ahead, status.Behind, changed, status.Staged.Count, status.Unstaged.Count,
            status.Untracked.Count, status.Conflicts.Count, merge, changed == 0 ? null : observedAt,
            staged is not null && unstaged is not null && (status.Tip is null || net is not null),
            lineStatus, staged, unstaged, net, tree.Locked);
        return new(row, status);

        async Task<GitDiffSize?> Numstat(string[] comparison)
        {
            var diff = await git.RunAsync(tree.Path, cancellationToken, [..gitConfig, ..Diff, ..comparison, "--"]);
            return diff.Output is null ? null : ParseNumstat(diff.Output);
        }
    }

    public static LocalGitWorktreeObservation Unavailable(LocalGitWorktreeLocation tree, string kind, string status)
    {
        var id = LocalGitInventory.Identity(tree.Path);
        var branch = tree.Branch?.StartsWith("refs/heads/", StringComparison.Ordinal) == true
            ? LocalGitInventory.PublicBranch(tree.Branch["refs/heads/".Length..]) : null;
        var baseRow = new LocalGitWorktreeData(id, kind, status,
            branch, tree.Tip is not null && tree.Branch is null, null, null, null, null, null, null, null,
            null, null, null, null, false, "unknown", null, null, null, tree.Locked);
        return new(baseRow, null);
    }

    public static LocalGitStatus ParseStatus(string output)
    {
        var parsed = new LocalGitStatus();
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            var line = parts[index];
            if (line.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                parsed.Branch = line["# branch.head ".Length..];
                parsed.Detached = parsed.Branch == "(detached)";
                parsed.Valid = true;
            }
            else if (line.StartsWith("# branch.oid ", StringComparison.Ordinal))
            {
                var tip = line["# branch.oid ".Length..];
                parsed.Tip = LocalGitInventory.IsHash(tip) ? tip : null;
            }
            else if (line.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                parsed.Upstream = line["# branch.upstream ".Length..];
            }
            else if (line.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var values = line["# branch.ab ".Length..].Split(' ');
                if (values.Length == 2 &&
                    int.TryParse(values[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ahead) &&
                    int.TryParse(values[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var behind) &&
                    ahead >= 0 && behind <= 0 && behind != int.MinValue)
                    (parsed.Ahead, parsed.Behind) = (ahead, -behind);
            }
            else if (line.StartsWith("? ", StringComparison.Ordinal))
            {
                parsed.Untracked.Add(line[2..]);
            }
            else if (line.Length > 2 && line[0] is '1' or '2' or 'u')
            {
                var fields = line.Split(' ', line[0] == '1' ? 9 : line[0] == '2' ? 10 : 11);
                if (fields.Length != (line[0] == '1' ? 9 : line[0] == '2' ? 10 : 11) || fields[1].Length != 2)
                    continue;
                var path = fields[^1];
                if (line[0] == 'u')
                {
                    parsed.Conflicts.Add(path);
                }
                else
                {
                    if (fields[1][0] != '.') parsed.Staged.Add(path);
                    if (fields[1][1] != '.') parsed.Unstaged.Add(path);
                    if (line[0] == '2') index++;
                }
            }
        }
        return parsed;
    }

    public static GitDiffSize? ParseNumstat(string output)
    {
        var added = 0L;
        var removed = 0L;
        var binary = 0;
        var files = 0;
        foreach (var line in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('\t', 3);
            if (fields.Length != 3 || fields[2].Length == 0) return null;
            if (fields[0] == "-" && fields[1] == "-") binary++;
            else if (long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var plus) &&
                     long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minus) &&
                     long.MaxValue - added >= plus && long.MaxValue - removed >= minus)
            {
                added += plus;
                removed += minus;
            }
            else return null;
            files++;
        }
        return new(added, removed, binary, files);
    }

    private static string? MetadataDirectory(string path)
    {
        var dotgit = Path.Combine(path, ".git");
        if (Directory.Exists(dotgit)) return dotgit;
        try
        {
            var info = new FileInfo(dotgit);
            if (!info.Exists || info.Length > 4096) return null;
            var value = File.ReadAllText(dotgit).Trim();
            return value.StartsWith("gitdir: ", StringComparison.Ordinal)
                ? LocalGitInventory.FullPath(value["gitdir: ".Length..], path) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (DateTime Index, DateTime Head)? IndexStamp(string? gitDirectory) =>
        gitDirectory is null ? null : (File.GetLastWriteTimeUtc(Path.Combine(gitDirectory, "index")),
            File.GetLastWriteTimeUtc(Path.Combine(gitDirectory, "HEAD")));

    private static string? Operation(string? gitDirectory)
    {
        if (gitDirectory is null) return null;
        if (File.Exists(Path.Combine(gitDirectory, "MERGE_HEAD"))) return "merge";
        if (Directory.Exists(Path.Combine(gitDirectory, "rebase-merge")) ||
            Directory.Exists(Path.Combine(gitDirectory, "rebase-apply"))) return "rebase";
        if (File.Exists(Path.Combine(gitDirectory, "CHERRY_PICK_HEAD"))) return "cherryPick";
        if (File.Exists(Path.Combine(gitDirectory, "REVERT_HEAD"))) return "revert";
        return null;
    }
}

internal sealed class LocalGitStatus
{
    public bool Valid { get; set; }
    public string? Branch { get; set; }
    public string? Tip { get; set; }
    public bool Detached { get; set; }
    public string? Upstream { get; set; }
    public int? Ahead { get; set; }
    public int? Behind { get; set; }
    public HashSet<string> Staged { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Unstaged { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Untracked { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Conflicts { get; } = new(StringComparer.Ordinal);
}

internal sealed record GitDiffSize(long AddedLines, long RemovedLines, int BinaryFiles, int Files)
{
    public static GitDiffSize Empty { get; } = new(0, 0, 0, 0);
}

internal sealed record LocalGitWorktreeObservation(LocalGitWorktreeData Data, LocalGitStatus? Status);
internal sealed record LocalGitWorktreeData(string Id, string Kind, string Status, string? Branch, bool Detached,
    string? Upstream, string? UpstreamStatus, int? Ahead, int? Behind, int? ChangedFiles,
    int? StagedFiles, int? UnstagedFiles, int? UntrackedFiles, int? ConflictedFiles, string? Operation,
    DateTimeOffset? DirtySince, bool LineStatsComplete, string LineStatsStatus, GitDiffSize? StagedDiff, GitDiffSize? UnstagedDiff,
    GitDiffSize? TrackedNet, bool Locked);
