using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class AttentionStore(string? path, ILogger logger)
{
    private const long MaxBytes = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal bool TryLoad(out AttentionCheckpoint checkpoint)
    {
        checkpoint = AttentionCheckpoint.Empty();
        try
        {
            if (path is null) throw new InvalidDataException("Invalid attention path.");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > MaxBytes) throw new InvalidDataException("Attention checkpoint exceeds the size limit.");
            var loaded = JsonSerializer.Deserialize<AttentionCheckpoint>(file, Json);
            if (loaded is not { Version: 1, Entries: not null, Attempts: not null, Closed: not null } ||
                loaded.Entries.Any(pair => pair.Value?.Observation is null || pair.Value.Observation.Id != pair.Key ||
                    pair.Value.Active is { } active && (pair.Value.LastValidAt is null || !ValidEpisode(active, pair.Key))) ||
                loaded.Closed.Any(episode => episode?.RecoveredAt is null || !ValidEpisode(episode, episode.Opening?.Id)))
                throw new InvalidDataException("Invalid attention checkpoint.");
            checkpoint = loaded;
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning("Cannot read Operations Center attention checkpoint ({FailureType})", ex.GetType().Name);
            return false;
        }
    }

    private static bool ValidEpisode(AttentionEpisode episode, string? id) =>
        id != null && episode.Opening is { EpisodeId.Length: > 0, Rule.Length: > 0, Source.Length: > 0 } opening &&
        episode.Latest is { } latest && opening.Id == id && latest.Id == id && opening.EpisodeId == latest.EpisodeId;

    internal bool TrySave(AttentionCheckpoint state)
    {
        try
        {
            if (path is null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".new";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, state, Json);
                if (file.Length > MaxBytes) throw new InvalidDataException("Attention checkpoint exceeds the size limit.");
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning("Cannot save Operations Center attention checkpoint ({FailureType})", ex.GetType().Name);
            return false;
        }
    }
}
