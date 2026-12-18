using System.Globalization;
using System.Text.Json;
using HomeOps.Api.Operations;

namespace HomeOps.Api.History.Baselines;

internal sealed partial class WakaBaselineReader
{
    private static DayData Project(JsonElement root, DateOnly date, DateTimeOffset requestedAt)
    {
        var start = Midnight(date);
        var end = Midnight(date.AddDays(1));
        if (TelemetryHttp.String(root, "timezone") != Stockholm.Zone.Id ||
            ParseInstant(root, "start") != start ||
            ParseInstant(root, "end") is not { } reportedEnd ||
            (reportedEnd != end && reportedEnd != end.AddSeconds(-1)))
        {
            throw new InvalidDataException("WakaTime durations do not cover the requested Stockholm date.");
        }

        var through = Earlier(requestedAt, end);
        var lower = EpochSeconds(start);
        var upper = EpochSeconds(through);
        var intervals = new List<Interval>();
        foreach (var row in TelemetryHttp.Array(root, "data").EnumerateArray())
        {
            if (Number(row, "time") is not { } time || Number(row, "duration") is not { } duration ||
                time < -62135596800m || time >= 253402300800m || duration < 0)
            {
                throw new InvalidDataException("Invalid WakaTime duration.");
            }

            var clippedStart = Math.Max(time, lower);
            var clippedEnd = time + Math.Min(duration, upper - time);
            if (clippedStart < clippedEnd)
                intervals.Add(new(ToUtcTicks(clippedStart), ToUtcTicks(clippedEnd)));
        }

        // Intersect with the covered day before coalescing overlaps and duplicate provider rows.
        intervals.Sort((first, second) => first.Start.CompareTo(second.Start));
        var merged = new List<Interval>();
        foreach (var interval in intervals)
        {
            if (merged.Count > 0 && merged[^1].End >= interval.Start)
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, interval.End) };
            else
                merged.Add(interval);
        }
        return new DayData(through, requestedAt + (through == end ? TimeSpan.FromHours(12) : TimeSpan.FromMinutes(10)),
            merged.ToArray());
    }

    private static DateTimeOffset? ParseInstant(JsonElement root, string property) =>
        DateTimeOffset.TryParse(TelemetryHttp.String(root, property), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var instant) ? instant : null;

    private static decimal? Number(JsonElement row, string property) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;

    private static decimal EpochSeconds(DateTimeOffset value) =>
        (decimal)(value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerSecond;

    private static long ToUtcTicks(decimal epochSeconds) =>
        DateTimeOffset.UnixEpoch.UtcTicks + (long)(epochSeconds * TimeSpan.TicksPerSecond);

    private sealed record DayData(DateTimeOffset Through, DateTimeOffset Expires, Interval[] Intervals);
    private sealed record Interval(long Start, long End);
}
