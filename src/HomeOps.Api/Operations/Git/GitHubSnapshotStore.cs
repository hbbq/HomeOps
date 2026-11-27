using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class GitHubSnapshotStore(string? path, string? contentRoot)
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private readonly string? _file = Resolve(path, contentRoot);

    public GitHubRepositoryTelemetry[] Read(DateTimeOffset now, string token)
    {
        if (_file is null)
        {
            return [];
        }

        try
        {
            using var file = File.OpenRead(_file);
            if (file.Length > MaximumBytes)
            {
                return [];
            }

            var checkpoint = JsonSerializer.Deserialize<Snapshot>(file);
            if (checkpoint is not { Version: 1, Repositories: { } repositories })
            {
                return [];
            }

            return repositories.Take(64).Where(repo => repo is not null && Valid(repo, token) &&
                repo.LastSuccessAt is { } observed && observed >= now.AddDays(-2) && observed <= now.AddMinutes(2))
                .DistinctBy(repo => repo.Repository, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Write(IEnumerable<GitHubRepositoryTelemetry> repositories)
    {
        if (_file is null)
        {
            return;
        }

        try
        {
            var retained = repositories.Where(repo => repo.LastSuccessAt is not null).Take(64).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(1, retained));
            if (bytes.Length > MaximumBytes)
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temporary = _file + ".writing";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, _file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Polling and availability are independent of the optional local history cache.
        }
    }

    private static bool Valid(GitHubRepositoryTelemetry repo, string token) =>
        GitHubNames.ValidRepository(repo.Repository) && TelemetryHttp.DisplayName(repo.Project, token) is not null &&
        repo.RepositoryId is > 0 && repo.Days is { Length: 30 } && repo.Weeks is { Length: <= 6 } &&
        repo.RecentMerges is { Length: <= 64 } &&
        (repo.DefaultBranch is null || GitHubNames.ValidBranch(repo.DefaultBranch) &&
            !repo.DefaultBranch.Contains(token, StringComparison.Ordinal)) &&
        (repo.DefaultTipSha is null || repo.DefaultTipSha.Length is 40 or 64 && repo.DefaultTipSha.All(char.IsAsciiHexDigit)) &&
        (repo.LatestReleaseVersion is null || GitHubNames.VersionTag(repo.LatestReleaseVersion) is not null);

    private static string? Resolve(string? path, string? contentRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(contentRoot))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path, contentRoot);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private sealed record Snapshot(int Version, GitHubRepositoryTelemetry[] Repositories);
}
