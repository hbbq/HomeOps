using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class LocalGitCheckpoint(string path, string root, ILogger log)
{
    private const int MaxFileSize = 12 * 1024 * 1024;
    private LocalGitState? state;
    private bool warned;
    private readonly string? checkpoint = LocalGitInventory.FullPath(path, root);

    internal IReadOnlyList<LocalGitSample> Samples => state?.Samples ?? [];

    internal LocalGitState Load()
    {
        if (state is not null) return state;
        if (checkpoint is not null)
        {
            try
            {
                using var stream = File.OpenRead(checkpoint);
                if (stream.Length <= MaxFileSize)
                {
                    var loaded = JsonSerializer.Deserialize<LocalGitState>(stream);
                    if (loaded is { Histories: not null, Dirty: not null, Samples: not null } &&
                        loaded.Histories.Count <= 128 && loaded.Dirty.Count <= 640 && loaded.Samples.Count <= 336)
                        return state = loaded;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                if (error is not FileNotFoundException and not DirectoryNotFoundException) Warn(error);
            }
        }
        return state = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
    }

    internal void Save(LocalGitState next)
    {
        state = next;
        if (checkpoint is null) return;
        try
        {
            var parent = Path.GetDirectoryName(checkpoint);
            if (parent is null) return;
            Directory.CreateDirectory(parent);
            var temporary = checkpoint + ".tmp";
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, next);
            }
            if (new FileInfo(temporary).Length <= MaxFileSize) File.Move(temporary, checkpoint, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Warn(error);
        }
    }

    private void Warn(Exception error)
    {
        if (warned) return;
        warned = true;
        log.LogWarning("Could not use the local Git telemetry checkpoint: {ErrorType}", error.GetType().Name);
    }

    internal static IReadOnlyList<LocalGitSample> Sample(IReadOnlyList<LocalGitSample> previous, DateTimeOffset now,
        int? dirtyRepositories, int? dirtyWorktrees, int? changedFiles, int? untrackedFiles)
    {
        var hour = new DateTimeOffset(now.UtcDateTime.Date.AddHours(now.UtcDateTime.Hour), TimeSpan.Zero);
        var recent = previous.Where(row => row.Hour >= hour.AddHours(-335) && row.Hour < hour).OrderBy(row => row.Hour);
        return recent.Append(new LocalGitSample(hour, now, dirtyRepositories, dirtyWorktrees, changedFiles, untrackedFiles))
            .TakeLast(336).ToArray();
    }
}

internal sealed record LocalGitDirty(DateTimeOffset Since, DateTimeOffset LastObservedAt);
internal sealed record LocalGitSample(DateTimeOffset Hour, DateTimeOffset ObservedAt, int? DirtyRepositories, int? DirtyWorktrees,
    int? ChangedFiles, int? UntrackedFiles);
internal sealed record LocalGitState(Dictionary<string, LocalGitCommitHistory> Histories,
    Dictionary<string, LocalGitDirty> Dirty, IReadOnlyList<LocalGitSample> Samples);
