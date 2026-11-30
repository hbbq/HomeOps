using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class ClaudeCapacityHistory
{
    private const int MaxRecords = 24_000;
    private const int MaxProjectedPerWindow = 960;
    private const int MaxRetentionDays = 30;
    private const int MaxFileBytes = 12 * 1024 * 1024;
    private const int CheckpointVersion = 1;
    private const int SegmentSanityLimit = int.MaxValue / 2;
    private static readonly TimeSpan ResetTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(5);
    private readonly List<ClaudeCapacityPoint> _points = [];
    private readonly HashSet<string> _interrupted = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastReceipt;
    private bool _prunedOnLoad;

    internal void Load(string path, DateTimeOffset now, int retentionDays)
    {
        _points.Clear();
        _interrupted.Clear();
        _lastReceipt = null;
        _prunedOnLoad = false;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > MaxFileBytes ||
                JsonSerializer.Deserialize<Checkpoint>(file) is not { Version: CheckpointVersion, Points: not null } stored)
            {
                return;
            }

            var cutoff = RetentionCutoff(now, retentionDays);
            var latest = now + ClockTolerance;
            _points.AddRange(stored.Points.Where(point => ValidStoredPoint(point, cutoff, latest))
                .OrderBy(point => point.Timestamp).DistinctBy(point => (point.WindowId, point.Timestamp)).TakeLast(MaxRecords));
            _lastReceipt = _points.LastOrDefault()?.Timestamp;
            if (stored.LastReceipt is { } received && received >= cutoff && received <= latest &&
                (_lastReceipt is null || received > _lastReceipt.Value))
            {
                _lastReceipt = received;
            }

            var known = _points.Select(point => point.WindowId).ToHashSet(StringComparer.Ordinal);
            _interrupted.UnionWith((stored.Interrupted ?? []).Where(id => id is not null && known.Contains(id)));
            _prunedOnLoad = _points.Count != stored.Points.Count || _lastReceipt != stored.LastReceipt ||
                _interrupted.Count != (stored.Interrupted?.Count ?? 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // An unavailable checkpoint leaves live collection usable.
        }
    }

    internal bool Record(ClaudeCapacitySample sample, DateTimeOffset now, int retentionDays, TimeSpan expectedInterval)
    {
        var pruned = Prune(now, retentionDays);
        var received = sample.ReceivedAt.ToUniversalTime();
        if (received < RetentionCutoff(now, retentionDays) || received > now + ClockTolerance ||
            _lastReceipt is { } previousReceipt && received <= previousReceipt)
        {
            return pruned;
        }

        var previous = _points.GroupBy(point => point.WindowId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var gapLimit = expectedInterval + TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, expectedInterval.Ticks / 5));
        foreach (var group in sample.Windows.Where(window => IsWindowId(window.Id)).GroupBy(window => window.Id, StringComparer.Ordinal))
        {
            var window = group.First();
            if (group.Skip(1).Any() || window.Status is not ("active" or "reported") ||
                window.UsedPercent is not (>= 0 and <= 100) || window is { Status: "active", ResetsAt: null } ||
                window.ResetsAt is { } expired && expired <= received)
            {
                continue;
            }

            var reset = window.ResetsAt?.ToUniversalTime();
            var start = NominalStart(window, reset, received);
            var used = window.UsedPercent.Value;
            var segment = 0;
            if (previous.TryGetValue(window.Id, out var last))
            {
                var anchor = _points.First(point => point.WindowId == window.Id && point.Segment == last.Segment);
                var interrupted = _interrupted.Contains(window.Id) || received - last.Timestamp > gapLimit || used < last.UsedPercent ||
                    !SameBoundary(reset, last.ResetsAt) || !SameBoundary(reset, anchor.ResetsAt) ||
                    !SameBoundary(start, last.NominalStartAt) || !SameBoundary(start, anchor.NominalStartAt) ||
                    last.ResetsAt is { } previousReset && received >= previousReset;
                segment = interrupted ? last.Segment + 1 : last.Segment;
            }

            _points.Add(new ClaudeCapacityPoint(received, window.Id, used, reset, start, segment));
            reported.Add(window.Id);
            _interrupted.Remove(window.Id);
        }

        _interrupted.UnionWith(previous.Keys.Where(id => !reported.Contains(id)));
        _lastReceipt = received;
        if (_points.Count > MaxRecords)
        {
            _points.RemoveRange(0, _points.Count - MaxRecords);
            RemoveUnusedInterruptions();
        }
        return true;
    }

    internal bool Prune(DateTimeOffset now, int retentionDays)
    {
        var cutoff = RetentionCutoff(now, retentionDays);
        var pointsRemoved = _points.RemoveAll(point => point.Timestamp < cutoff) > 0;
        var changed = pointsRemoved || _prunedOnLoad;
        _prunedOnLoad = false;
        if (pointsRemoved)
        {
            RemoveUnusedInterruptions();
        }
        if (_lastReceipt is { } last && last < cutoff)
        {
            _lastReceipt = null;
            changed = true;
        }
        return changed;
    }

    internal IReadOnlyList<ClaudeCapacityPoint> Project(DateTimeOffset now, int retentionDays)
    {
        var cutoff = RetentionCutoff(now, retentionDays);
        return _points.Where(point => point.Timestamp >= cutoff && point.Timestamp <= now)
            .GroupBy(point => point.WindowId, StringComparer.Ordinal)
            .SelectMany(group => group.GroupBy(point => (point.Segment, QuarterHour(point.Timestamp)))
                .Select(bucket => bucket.Last()).TakeLast(MaxProjectedPerWindow))
            .OrderBy(point => point.Timestamp).ThenBy(point => point.WindowId, StringComparer.Ordinal).ToArray();
    }

    internal void Save(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new Checkpoint(CheckpointVersion, _lastReceipt, _points, _interrupted.ToArray()));
                if (file.Length > MaxFileBytes)
                {
                    throw new IOException("Claude capacity history exceeds its size limit.");
                }
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void RemoveUnusedInterruptions()
    {
        if (_interrupted.Count == 0) return;
        var known = _points.Select(point => point.WindowId).ToHashSet(StringComparer.Ordinal);
        _interrupted.RemoveWhere(id => !known.Contains(id));
    }

    private static DateTimeOffset RetentionCutoff(DateTimeOffset now, int retentionDays) =>
        now.AddDays(-Math.Clamp(retentionDays, 1, MaxRetentionDays));

    private static long QuarterHour(DateTimeOffset time) => time.ToUnixTimeSeconds() / 900;

    private static DateTimeOffset? NominalStart(ClaudeCapacityWindow window, DateTimeOffset? reset, DateTimeOffset received)
    {
        if (window.Status != "active" || reset is not { } end || window.WindowMinutes is not (> 0 and <= 129_600))
        {
            return null;
        }

        var start = end.AddMinutes(-window.WindowMinutes.Value);
        return start <= received ? start : null;
    }

    private static bool SameBoundary(DateTimeOffset? left, DateTimeOffset? right) =>
        left == right || left is { } a && right is { } b && (a - b).Duration() <= ResetTolerance;

    private static bool IsWindowId(string? id) => id is "five_hour" or "seven_day" or "seven_day_opus" or
        "seven_day_sonnet" or "seven_day_fable" or "seven_day_haiku" or "seven_day_oauth_apps";

    private static bool ValidStoredPoint(ClaudeCapacityPoint? point, DateTimeOffset cutoff, DateTimeOffset latest) =>
        point is not null && IsWindowId(point.WindowId) && point.Timestamp >= cutoff && point.Timestamp <= latest &&
        point.UsedPercent is >= 0 and <= 100 && point.Segment is >= 0 and < SegmentSanityLimit &&
        (point.ResetsAt is null || point.ResetsAt > point.Timestamp) &&
        (point.NominalStartAt is null || point.ResetsAt is not null && point.NominalStartAt <= point.Timestamp);

    private sealed record Checkpoint(int Version, DateTimeOffset? LastReceipt, IReadOnlyList<ClaudeCapacityPoint> Points,
        IReadOnlyList<string>? Interrupted);
}
