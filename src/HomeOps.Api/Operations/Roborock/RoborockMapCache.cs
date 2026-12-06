namespace HomeOps.Api.Operations;

internal sealed class RoborockMapCache
{
    internal const string PathPrefix = "/api/operations/roborock-s5/map/";
    private readonly object _gate = new();
    private Entry? _latest;
    private Entry? _previous;

    internal bool Store(byte[] image, long run, DateTimeOffset fetchedAt, TimeSpan freshFor)
    {
        if (!BoundedPng.IsValid(image))
            return false;

        lock (_gate)
        {
            _previous = _latest;
            _latest = new(Guid.NewGuid().ToString("N"), image, run, fetchedAt, fetchedAt + freshFor);
        }
        return true;
    }

    internal RoborockMap? Describe(long run)
    {
        lock (_gate)
            return _latest is { } entry
                ? new(PathPrefix + entry.Key, entry.FetchedAt, entry.Run == run ? entry.FreshUntil : entry.FetchedAt)
                : null;
    }

    internal static string? ImageKey(string rawTarget)
    {
        if (!rawTarget.StartsWith(PathPrefix, StringComparison.Ordinal))
            return null;
        var key = rawTarget[PathPrefix.Length..];
        return key.Length == 32 && key.All(char.IsAsciiHexDigitLower) ? key : null;
    }

    internal byte[]? Get(string key)
    {
        lock (_gate)
            return _latest?.Key == key ? _latest.Image : _previous?.Key == key ? _previous.Image : null;
    }

    private sealed record Entry(string Key, byte[] Image, long Run, DateTimeOffset FetchedAt, DateTimeOffset FreshUntil);
}
