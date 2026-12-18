namespace HomeOps.Api.Operations;

internal sealed record SmartThingsAttentionReading(AttentionIssue Issue, DateTimeOffset Timestamp,
    DateTimeOffset? FreshUntil = null);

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
            if (reading.FreshUntil is { } expires)
                yield return new("condition", id, Source, issue.Text, issue.Project == Source ? "" : issue.Project ?? "",
                    reading.Timestamp, expires);
            else
                yield return new("resolve", id, Source, Source, "", reading.Timestamp);
        }
    }
}
