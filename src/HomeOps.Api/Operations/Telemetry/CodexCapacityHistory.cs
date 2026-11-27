using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class CodexCapacityHistory
{
    private const int MaxRecords = 12000;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan Sampling = TimeSpan.FromMinutes(15);
    private readonly List<StoredPoint> _points = [];

    internal void Load(string? path, DateTimeOffset now)
    {
        if (path is null)
        {
            return;
        }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length <= 4 * 1024 * 1024)
            {
                var stored = JsonSerializer.Deserialize<StoredHistory>(file);
                if (stored is { Version: 1, Points: not null })
                {
                    _points.AddRange(stored.Points.Where(point => point is { Point: not null } &&
                        point.Source is "appServer" or "agentController" && point.Point.Timestamp >= now - Retention &&
                        point.Point.Timestamp <= now.AddMinutes(2)).OrderBy(point => point.Point.Timestamp).TakeLast(MaxRecords));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or malformed history cannot interrupt current capacity reads.
        }
    }

    internal bool Record(CodexCapacitySample sample, DateTimeOffset now)
    {
        var changed = _points.RemoveAll(point => point.Point.Timestamp < now - Retention) > 0;
        if (sample.CapturedAt < now - Retention)
        {
            return changed;
        }

        foreach (var window in sample.Windows)
        {
            var previous = _points.LastOrDefault(point => point.Source == sample.Source && point.Point.WindowId == window.Id);
            if (previous is not null && (previous.Point.Timestamp >= sample.CapturedAt ||
                sample.CapturedAt - previous.Point.Timestamp < Sampling &&
                previous.Point.UsedPercent == window.UsedPercent && previous.ResetsAt == window.ResetsAt))
            {
                continue;
            }

            _points.Add(new StoredPoint(sample.Source, new CodexCapacityPoint(sample.CapturedAt, window.UsedPercent,
                window.Id, window.Label), window.ResetsAt));
            changed = true;
        }
        if (_points.Count > MaxRecords)
        {
            _points.Sort((a, b) => a.Point.Timestamp.CompareTo(b.Point.Timestamp));
            _points.RemoveRange(0, _points.Count - MaxRecords);
        }
        return changed;
    }

    internal IReadOnlyList<CodexCapacityPoint> Project(string source,
        IReadOnlyList<CodexCapacityWindow> windows, DateTimeOffset now)
    {
        var ids = windows.Select(window => window.Id).ToHashSet(StringComparer.Ordinal);
        return _points.Where(point => point.Source == source && ids.Contains(point.Point.WindowId) &&
            point.Point.Timestamp >= now - Retention)
            .Select(point => point.Point with { ResetsAt = point.ResetsAt })
            .GroupBy(point => (point.WindowId, Period: point.Timestamp.ToUnixTimeSeconds() / 3600))
            .Select(group => group.MaxBy(point => point.Timestamp)!)
            .OrderBy(point => point.Timestamp).TakeLast(720).ToArray();
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var file = File.Create(temp))
        {
            JsonSerializer.Serialize(file, new StoredHistory(1, _points));
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private sealed record StoredPoint(string Source, CodexCapacityPoint Point, DateTimeOffset? ResetsAt);
    private sealed record StoredHistory(int Version, IReadOnlyList<StoredPoint> Points);
}
