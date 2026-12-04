namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexMonitorProjects
{
    private readonly string workspace;
    private readonly string worktrees;
    private readonly CodexActivityProjects projects;
    private readonly Dictionary<string, string?> linkedProjects = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset expires;

    internal CodexMonitorProjects(string workspace, string worktrees)
    {
        this.workspace = Path.GetFullPath(workspace);
        this.worktrees = Path.GetFullPath(worktrees);
        projects = new(this.workspace, this.worktrees);
    }

    internal void BeginCycle(DateTimeOffset now)
    {
        if (now < expires) return;
        linkedProjects.Clear();
        expires = now.AddMinutes(1);
    }

    internal string? Resolve(string? cwd, string? project)
    {
        if (SafeText(project, 128) is { } known) return known;
        if (cwd is null) return null;
        var mapped = projects.Location(cwd);
        if (mapped is not ("Utanför BQ" or "Okänt projekt" or "BQ (roten)")) return mapped;
        return LinkedProject(cwd) ?? DirectoryLabel(cwd);
    }

    // Codex stores extended-length Windows paths in SQLite. Use ordinary DOS/UNC notation for
    // comparison and display, preserving the directory even when it isn't in a known repository.
    internal static string? WorkingDirectory(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 } || value.Any(char.IsControl)) return null;
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            value = @"\\" + value[8..];
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal) && value.Length >= 7 &&
                 char.IsAsciiLetter(value[4]) && value[5] == ':' && value[6] == '\\')
            value = value[4..];
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal) || value.StartsWith(@"\\.\", StringComparison.Ordinal))
            return null;

        try
        {
            if (Path.IsPathFullyQualified(value)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
            if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal)) return value.TrimEnd('/') is { Length: > 0 } path ? path : "/";
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
        }
        return null;
    }

    internal static string? DirectoryLabel(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var lastSeparator = trimmed.LastIndexOfAny(['/', '\\']);
        return trimmed.Length == 0 ? path : trimmed[(lastSeparator + 1)..];
    }

    internal static string? SafeText(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = value[..Math.Min(value.Length, maximum)].Trim();
        if (clean.Any(char.IsControl))
            clean = string.Create(clean.Length, clean, static (target, text) =>
            {
                for (var index = 0; index < target.Length; index++)
                    target[index] = char.IsControl(text[index]) ? ' ' : text[index];
            }).Trim();
        return clean.Length > 0 ? clean : null;
    }

    private string? LinkedProject(string cwd)
    {
        if (!Path.IsPathFullyQualified(cwd) || cwd.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (FirstChild(worktrees, cwd) is not { } worktreeName) return null;
        if (linkedProjects.TryGetValue(worktreeName, out var cached)) return cached;
        if (linkedProjects.Count >= 128) return null;

        string? linked = null;
        try
        {
            var directory = Path.Combine(worktrees, worktreeName);
            var git = new FileInfo(Path.Combine(directory, ".git"));
            if (CodexLocalPath.IsDirectory(directory) && git.Exists &&
                (git.Attributes & FileAttributes.ReparsePoint) == 0 && git.Length is > 0 and <= 4096)
            {
                using var stream = new FileStream(git.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var buffer = new char[4096];
                var read = reader.ReadBlock(buffer, 0, buffer.Length);
                var marker = new string(buffer, 0, read).Trim();
                if (read < buffer.Length && marker.StartsWith("gitdir: ", StringComparison.Ordinal))
                {
                    var path = Path.GetFullPath(marker[8..], directory);
                    if (FirstChild(workspace, path) is { } project &&
                        Path.GetRelativePath(Path.Combine(workspace, project), path)
                            .StartsWith(Path.Combine(".git", "worktrees") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        var mapped = projects.Location(Path.Combine(workspace, project));
                        if (mapped is not ("Utanför BQ" or "Okänt projekt")) linked = mapped;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return linkedProjects[worktreeName] = linked;
    }

    private static string? FirstChild(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative == "." || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
    }
}
