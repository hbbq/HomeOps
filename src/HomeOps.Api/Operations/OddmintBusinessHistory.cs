using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class OddmintBusinessHistory
{
    private const int RetainedHours = 336;
    private readonly string? path;
    private readonly ILogger logger;
    private readonly SortedDictionary<DateTimeOffset, OddmintBusinessHour> rows = new();
    private bool loaded;
    private bool dirty;
    private bool failed;
    private DateTimeOffset nextWriteAt;

    public OddmintBusinessHistory(string? path, string contentRoot, ILogger logger)
    {
        this.logger = logger;
        try
        {
            this.path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, contentRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            logger.LogWarning("The Oddmint business history path is invalid");
        }
    }

    public IReadOnlyList<OddmintBusinessHour> Observe(OddmintBusinessHour? sample, DateTimeOffset now)
    {
        var latestHour = Hour(now);
        var oldest = latestHour.AddHours(1 - RetainedHours);
        Load(oldest, now);
        foreach (var expired in rows.Keys.TakeWhile(hour => hour < oldest).ToArray())
        {
            dirty |= rows.Remove(expired);
        }

        if (sample is not null && sample.ObservedAt >= oldest && sample.ObservedAt <= now)
        {
            var hour = Hour(sample.ObservedAt);
            if (!rows.TryGetValue(hour, out var previous) || sample.ObservedAt > previous.ObservedAt)
            {
                rows[hour] = sample;
                dirty = true;
            }
        }

        if (dirty && now >= nextWriteAt)
        {
            nextWriteAt = now.AddMinutes(5);
            Save();
        }

        return rows.Values.ToArray();
    }

    private static DateTimeOffset Hour(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    private void Load(DateTimeOffset oldest, DateTimeOffset now)
    {
        if (loaded || path is null) return;
        loaded = true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 512 * 1024) throw new InvalidDataException("Oddmint business history size limit exceeded.");
            var prior = JsonSerializer.Deserialize<OddmintBusinessHour[]>(stream) ?? [];
            foreach (var row in prior.Where(item => item is not null && item.ObservedAt >= oldest &&
                         item.ObservedAt <= now).OrderBy(item => item.ObservedAt))
            {
                rows[Hour(row.ObservedAt)] = row;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not load Oddmint business history ({FailureType})", exception.GetType().Name);
        }
    }

    private void Save()
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, rows.Values.ToArray());
            }
            File.Move(temporary, path, overwrite: true);
            dirty = false;
            failed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!failed)
            {
                logger.LogWarning("Could not persist Oddmint business history ({FailureType})", exception.GetType().Name);
                failed = true;
            }
        }
    }
}

internal sealed record OddmintBusinessHour(DateTimeOffset ObservedAt, int? Working, int? Queued, int? Ready,
    int? Waiting, int? Blocked, int? OwnerDecisions, int? ActiveInitiatives, int? ActiveExperiments)
{
    internal bool HasMetrics() => Working is not null || Queued is not null || Ready is not null || Waiting is not null ||
        Blocked is not null || OwnerDecisions is not null || ActiveInitiatives is not null || ActiveExperiments is not null;
}
