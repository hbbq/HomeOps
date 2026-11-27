using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static class LocalGitInventory
{
    private const int MaxRegistryBytes = 1024 * 1024;

    public static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsCheckout(string path) =>
        Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));

    public static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    public static string Identity(string path)
    {
        var key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
    }

    public static string? SafeName(string? name) =>
        name is { Length: > 0 and <= 100 } && name.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '/')
            ? name : null;

    public static string? PublicBranch(string? value)
    {
        var name = SafeName(value);
        if (name is null) return null;
        var parts = name.Split('/');
        for (var index = 0; index + 1 < parts.Length; index++)
        {
            if (parts[index] != "agent") continue;
            var dash = parts[index + 1].IndexOf('-');
            var number = dash > 0 ? parts[index + 1][..dash] : parts[index + 1];
            if (number is { Length: > 0 and <= 10 } && number.All(char.IsAsciiDigit))
            {
                // AgentController appends the issue title as a slug after the stable issue number.
                return string.Join('/', parts.Take(index + 1).Append(number));
            }
        }
        return name;
    }

    public static bool IsHash(string text) => text.Length is 40 or 64 &&
        text.All(char.IsAsciiHexDigit) && text.Any(character => character != '0');

    public static string? RepositoryName(string? remote)
    {
        if (string.IsNullOrWhiteSpace(remote)) return null;
        if (remote.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            return Slug(remote["git@github.com:".Length..]);
        return Uri.TryCreate(remote, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http" or "ssh" or "git" &&
            uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            (uri.IsDefaultPort || uri.Scheme == "ssh" && uri.Port == 22) &&
            uri.Fragment.Length == 0 && uri.Query.Length == 0
            ? Slug(uri.AbsolutePath.Trim('/')) : null;
    }

    public static string? Slug(string? value)
    {
        if (value is null) return null;
        var name = value.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? value[..^4] : value;
        var parts = name.Split('/');
        return parts.Length == 2 && parts[0].Length <= 39 &&
            parts[0].Length > 0 && parts[0].All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
            parts[1] is not ("." or "..") && parts[1].Length <= 100 &&
            parts[1].Length > 0 && parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
            ? name : null;
    }

    public static IReadOnlyList<LocalGitRegistration> Registrations(string path, string root)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxRegistryBytes) return [];
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("repos", out var entries) || entries.ValueKind != JsonValueKind.Object)
                return [];
            var result = new List<LocalGitRegistration>();
            foreach (var entry in entries.EnumerateObject().Take(128))
            {
                if (entry.Value.ValueKind != JsonValueKind.Object || Slug(String(entry.Value, "github")) is not { } repository)
                    continue;
                var directory = FullPath(String(entry.Value, "path"), root);
                var worktreeRoot = FullPath(String(entry.Value, "worktree_root"), root);
                var project = SafeName(directory is null ? entry.Name : Path.GetFileName(directory));
                if (project is null) continue;
                bool? enabled = entry.Value.TryGetProperty("enabled", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? value.GetBoolean() : null;
                result.Add(new(repository, project, directory, worktreeRoot, enabled));
            }
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<LocalGitWorktreeLocation> Worktrees(string output)
    {
        var rows = new List<LocalGitWorktreeLocation>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\0'))
        {
            if (line.Length == 0)
            {
                if (fields.TryGetValue("worktree", out var path) && Path.IsPathFullyQualified(path))
                {
                    var oid = fields.GetValueOrDefault("HEAD");
                    rows.Add(new(Path.GetFullPath(path), oid is not null && IsHash(oid) ? oid : null,
                        fields.GetValueOrDefault("branch"), fields.ContainsKey("locked"),
                        fields.ContainsKey("prunable"), fields.ContainsKey("bare")));
                }
                fields.Clear();
                continue;
            }
            var separator = line.IndexOf(' ');
            fields[separator < 0 ? line : line[..separator]] = separator < 0 ? "" : line[(separator + 1)..];
        }
        return rows;
    }

    public static IReadOnlyList<LocalGitRef> Refs(string output)
    {
        var result = new List<LocalGitRef>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length != 6 || !IsHash(fields[1])) continue;
            result.Add(new(fields[0], fields[1], fields[2], Epoch(fields[3]), Epoch(fields[4]), fields[5]));
        }
        return result;
    }

    public static LocalGitConfig Config(string? output)
    {
        var urls = new Dictionary<string, string?>(StringComparer.Ordinal);
        var upstreams = new Dictionary<string, string>(StringComparer.Ordinal);
        var partial = false;
        var worktreeConfig = false;
        foreach (var line in (output ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('\n');
            if (separator < 0) continue;
            var key = line[..separator];
            var value = line[(separator + 1)..];
            if (key.StartsWith("remote.", StringComparison.Ordinal) && key.EndsWith(".url", StringComparison.Ordinal))
            {
                var name = SafeName(key["remote.".Length..^".url".Length]);
                if (name is not null) urls.TryAdd(name, RepositoryName(value));
            }
            else if (key.StartsWith("branch.", StringComparison.Ordinal) && key.EndsWith(".remote", StringComparison.Ordinal))
            {
                upstreams[key["branch.".Length..^".remote".Length]] = value;
            }
            else if (key == "extensions.worktreeconfig")
                worktreeConfig = !value.Equals("false", StringComparison.OrdinalIgnoreCase) && value is not ("0" or "no" or "off");
            else if (key == "extensions.partialclone" ||
                     key.StartsWith("remote.", StringComparison.Ordinal) && key.EndsWith(".promisor", StringComparison.Ordinal) &&
                     !value.Equals("false", StringComparison.OrdinalIgnoreCase) && value is not ("0" or "no" or "off"))
            {
                partial = true;
            }
        }
        return new(urls, upstreams, partial, worktreeConfig);
    }

    public static LocalGitDefault Default(IReadOnlyList<LocalGitRef> refs, string? primaryRemote)
    {
        const string heads = "refs/heads/";
        var branches = refs.Where(item => item.Name.StartsWith(heads, StringComparison.Ordinal)).ToArray();
        var remotePrefix = primaryRemote is null ? null : $"refs/remotes/{primaryRemote}/";
        if (remotePrefix is not null)
        {
            var symbol = refs.FirstOrDefault(item => item.Name == remotePrefix + "HEAD")?.Symbol;
            if (symbol is not null && symbol.StartsWith(remotePrefix, StringComparison.Ordinal))
            {
                var branch = symbol[remotePrefix.Length..];
                return Build(branch, "remoteHead");
            }
        }
        if (branches.Any(item => item.Name == heads + "main")) return Build("main", "convention");
        if (branches.Any(item => item.Name == heads + "master")) return Build("master", "convention");
        if (branches.Length == 1) return Build(branches[0].Name[heads.Length..], "soleLocalBranch");
        return new(null, "unknown", null, null);

        LocalGitDefault Build(string branch, string evidence) => new(branch, evidence,
            branches.FirstOrDefault(item => item.Name == heads + branch)?.Hash,
            remotePrefix is null ? null : refs.FirstOrDefault(item => item.Name == remotePrefix + branch)?.Hash);
    }

    public static DateTimeOffset? Epoch(string input) =>
        long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) &&
        seconds is >= -62135596800 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public static string? FullPath(string? value, string root)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return Path.GetFullPath(value, root);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record LocalGitRegistration(string Repository, string Project, string? Path, string? WorktreeRoot, bool? Enabled);
internal sealed record LocalGitWorktreeLocation(string Path, string? Tip, string? Branch, bool Locked, bool Prunable, bool Bare);
internal sealed record LocalGitRef(string Name, string Hash, string Symbol, DateTimeOffset? CreatedAt, DateTimeOffset? CommitAt, string Upstream);
internal sealed record LocalGitConfig(IReadOnlyDictionary<string, string?> Urls, IReadOnlyDictionary<string, string> Upstreams, bool PartialClone, bool WorktreeConfig);
internal sealed record LocalGitDefault(string? Branch, string Evidence, string? LocalTip, string? TrackingTip);
