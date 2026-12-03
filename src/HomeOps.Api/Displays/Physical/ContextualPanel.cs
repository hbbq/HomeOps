namespace HomeOps.Api.Displays.Physical;

internal sealed record ContextualPanel(
    string Kind, int Priority, string Freshness, DateTimeOffset FreshUntil, DateTimeOffset ExpiresAt, object Content)
{
    internal static ContextualPanel? Lease(string kind, int priority, DateTimeOffset now,
        DateTimeOffset observedAt, bool sourceFresh, DateTimeOffset? visibleUntil, object content)
    {
        if (observedAt > now)
            return null;

        var freshUntil = sourceFresh ? observedAt.AddSeconds(20) : observedAt;
        var expiresAt = observedAt.AddMinutes(1);
        if (visibleUntil is { } limit && limit < expiresAt)
            expiresAt = limit;
        if (now >= expiresAt)
            return null;

        return new(kind, priority, now < freshUntil ? "fresh" : "stale", freshUntil, expiresAt, content);
    }
}
