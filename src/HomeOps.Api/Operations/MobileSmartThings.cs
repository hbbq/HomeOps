using System.Globalization;
using HomeOps.Api.Acquisition;

namespace HomeOps.Api.Operations;

internal sealed record QuietDeviceEvidence(DateTimeOffset? ReceivedAt, DateTimeOffset? ChangedAt, StreamChange? Battery)
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    internal string Describe(DateTimeOffset now)
    {
        var message = ReceivedAt is { } receipt ? $"Last received · {When(receipt)}" :
            ChangedAt is { } change ? $"Last recorded change · {When(change)}" : "No recorded measurements";
        if (Battery is { Value: >= 0 and <= 100 } battery)
            message += $"\nBattery {battery.Value.ToString("0.#", CultureInfo.InvariantCulture)}% · {When(battery.Timestamp)}";
        return message;

        string When(DateTimeOffset at)
        {
            var local = TimeZoneInfo.ConvertTime(at, Stockholm);
            var age = now - at;
            var date = local.ToString(local.Year == TimeZoneInfo.ConvertTime(now, Stockholm).Year
                ? "d MMM HH:mm" : "d MMM yyyy HH:mm", CultureInfo.InvariantCulture);
            return age.TotalDays >= 1 ? $"{date} ({age.Days}d ago)" :
                age.TotalHours >= 1 ? $"{date} ({age.Hours}h ago)" : date;
        }
    }
}

internal sealed record SmartThingsAttentionReading(AttentionIssue Issue, DateTimeOffset Timestamp,
    DateTimeOffset? FreshUntil = null, QuietDeviceEvidence? QuietDevice = null);

internal sealed class MobileSmartThings
{
    internal const string IdPrefix = "smartthings:";
    private const string Source = "SmartThings";
    private readonly Dictionary<string, DateTimeOffset> last = new(StringComparer.Ordinal);

    internal IEnumerable<MobilePost> Observe(IReadOnlyList<SmartThingsAttentionReading> readings)
    {
        foreach (var reading in readings)
        {
            var issue = reading.Issue;
            var id = IdPrefix + issue.Id;
            if (last.TryGetValue(id, out var timestamp) && reading.Timestamp <= timestamp) continue;
            last[id] = reading.Timestamp;
            if (reading.FreshUntil is { } until && reading.QuietDevice is { } device)
                yield return new("condition", id, Source, $"{issue.Project} · No measurements",
                    device.Describe(reading.Timestamp), reading.Timestamp, until);
            else if (reading.FreshUntil is { } expires)
                yield return new("condition", id, Source, issue.Text, issue.Project == Source ? "" : issue.Project ?? "",
                    reading.Timestamp, expires);
            else
                yield return new("resolve", id, Source, Source, "", reading.Timestamp);
        }
    }
}
