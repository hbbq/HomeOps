namespace HomeOps.Api.Operations;

internal sealed class CodexActivityProjects
{
    private readonly string _workspace;
    private readonly string _worktrees;
    private readonly Dictionary<string, string> _projects;

    internal CodexActivityProjects(string workspace, string worktrees)
        : this(workspace, worktrees, FindProjects(workspace))
    {
    }

    internal CodexActivityProjects(string workspace, string worktrees, IEnumerable<string> projects)
    {
        _workspace = Normalized(workspace);
        _worktrees = Normalized(worktrees);
        _projects = projects.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(project => project, StringComparer.OrdinalIgnoreCase);
    }

    internal string Location(string? path)
    {
        if (path is null || !Path.IsPathFullyQualified(path)) return "Okänt projekt";
        string actual;
        try
        {
            actual = Normalized(path);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return "Okänt projekt";
        }
        if (actual.Equals(_workspace, StringComparison.OrdinalIgnoreCase)) return "BQ (roten)";
        if (FirstChild(actual, _workspace) is { } child && _projects.TryGetValue(child, out var project)) return project;
        if (FirstChild(actual, _worktrees) is { } tree && tree.LastIndexOf('-') is > 0 and var separator &&
            tree[(separator + 1)..] is { Length: > 0 } issue && issue.All(char.IsAsciiDigit) &&
            _projects.TryGetValue(tree[..separator], out project))
            return project;
        return "Utanför BQ";
    }

    internal void AddProject(HashSet<string> projects, string? path)
    {
        var location = Location(path);
        if (_projects.TryGetValue(location, out var project)) projects.Add(project);
    }

    private static IEnumerable<string> FindProjects(string workspace)
    {
        if (!Directory.Exists(workspace)) return [];
        return Directory.EnumerateDirectories(workspace)
            .Where(path => Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")))
            .Select(Path.GetFileName).OfType<string>()
            .Where(name => name.Length is > 0 and <= 48 &&
                name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'));
    }

    private static string? FirstChild(string path, string root)
    {
        if (!path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return null;
        var child = path.AsSpan(root.Length + 1);
        var slash = child.IndexOf('/');
        return (slash < 0 ? child : child[..slash]).ToString();
    }

    private static string Normalized(string path) => Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
}