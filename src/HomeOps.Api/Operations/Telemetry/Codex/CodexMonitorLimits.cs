using System.Globalization;
using System.Text.RegularExpressions;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed partial class CodexMonitorLimits(string home, string workspace)
{
    private readonly Dictionary<string, CodexValue<int>?> cache = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset now, expires;

    internal void BeginCycle(DateTimeOffset at)
    {
        now = at;
        if (at < expires) return;
        cache.Clear();
        expires = at.AddSeconds(30);
    }

    internal CodexValue<int>? Read(string? cwd)
    {
        var path = ProjectConfig(cwd);
        // Current on-disk settings are evidence of configuration, not of a running agent's effective override.
        return (path is null ? null : ReadFile(path, "projectConfig")) ?? ReadFile(Path.Combine(home, "config.toml"), "userConfig");
    }

    private string? ProjectConfig(string? cwd)
    {
        if (cwd is null || !Path.IsPathFullyQualified(cwd) || cwd.StartsWith(@"\", StringComparison.Ordinal)) return null;
        try
        {
            var relative = Path.GetRelativePath(workspace, cwd);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            var project = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            return Path.Combine(workspace, project, ".codex", "config.toml");
        }
        catch (ArgumentException) { return null; }
    }

    private CodexValue<int>? ReadFile(string path, string source)
    {
        if (cache.TryGetValue(path, out var cached)) return cached;
        if (cache.Count >= 128) return null;
        CodexValue<int>? value = null;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length < 64 * 1024 && NoReparsePoints(info))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var buffer = new char[64 * 1024];
                var read = reader.ReadBlock(buffer, 0, buffer.Length);
                if (read < buffer.Length)
                {
                    var agents = false;
                    foreach (var line in new string(buffer, 0, read).Split('\n'))
                    {
                        var content = line.Trim();
                        if (content.StartsWith('['))
                            agents = AgentsSection().IsMatch(content);
                        if (!agents) continue;
                        var match = AgentLimit().Match(content);
                        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                                out var limit) && limit > 0)
                            value = new(limit, new(source, now, info.LastWriteTimeUtc, "fresh"));
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        cache[path] = value;
        return value;
    }

    private static bool NoReparsePoints(FileInfo file)
    {
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    [GeneratedRegex(@"^\[\s*agents\s*\]\s*(?:#.*)?$")]
    private static partial Regex AgentsSection();

    [GeneratedRegex(@"^(?:max_concurrent_threads_per_session|max_threads)\s*=\s*(\d+)\s*(?:#.*)?$")]
    private static partial Regex AgentLimit();
}
