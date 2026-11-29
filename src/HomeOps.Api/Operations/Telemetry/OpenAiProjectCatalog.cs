using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomeOps.Api.Operations;

internal sealed record OpenAiCatalogEntry(string Id, string Name, string Kind);
internal sealed record OpenAiCatalogStatus(string Status, DateTimeOffset? LastSuccessAt);

// The collector serializes polls. Replace the catalog only after every page has succeeded.
internal sealed partial class OpenAiProjectCatalog(TimeProvider clock)
{
    private const string Endpoint = "https://api.openai.com/v1/organization/projects?include_archived=true&limit=100";
    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?:sk-|waka_)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialPrefix();

    private DateTimeOffset? _retryAt;
    public IReadOnlyDictionary<string, OpenAiCatalogEntry> Entries { get; private set; } =
        new Dictionary<string, OpenAiCatalogEntry>(StringComparer.Ordinal);
    public OpenAiCatalogStatus Status { get; private set; } = new("unavailable", null);

    public async Task RefreshAsync(HttpClient client, string secret, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (_retryAt > now) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var projects = new Dictionary<string, OpenAiCatalogEntry>(StringComparer.Ordinal);
            string? after = null;
            do
            {
                var uri = new Uri(Endpoint + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)));
                using var page = await TelemetryHttp.GetAsync(client, uri, secret, clock, timeout.Token);
                var root = page.RootElement;
                string? last = null;
                foreach (var item in TelemetryHttp.Array(root, "data").EnumerateArray())
                {
                    var id = TelemetryHttp.DisplayName(TelemetryHttp.String(item, "id"), secret);
                    var name = TelemetryHttp.String(item, "name");
                    var status = TelemetryHttp.String(item, "status");
                    if (id is null || string.IsNullOrWhiteSpace(name) || status is not ("active" or "archived"))
                        throw new InvalidDataException("Incomplete OpenAI project metadata.");

                    // Accept punctuation and localized names. A suspect label falls back to its safe ID.
                    if (name.Length > 256 || name.Any(char.IsControl) || name.Contains(secret, StringComparison.Ordinal)
                        || CredentialPrefix().IsMatch(name))
                        name = id;
                    var kind = name.Equals("Default Project", StringComparison.OrdinalIgnoreCase) ? "default" : status;
                    if (!projects.TryAdd(id, new(id, name, kind)))
                        throw new InvalidDataException("Repeated OpenAI project in catalog.");
                    last = id;
                }
                if (!root.TryGetProperty("has_more", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Incomplete OpenAI project pagination.");
                after = null;
                if (more.GetBoolean())
                {
                    after = TelemetryHttp.String(root, "last_id");
                    if (last is null || after != last)
                        throw new InvalidDataException("Invalid OpenAI project cursor.");
                }
            } while (after is not null);

            Entries = projects;
            Status = new("fresh", clock.GetUtcNow());
            _retryAt = null;
            return;
        }
        catch (TelemetryRequestException error)
        {
            _retryAt = error.RetryAt;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
            InvalidOperationException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            _retryAt = now.AddMinutes(5);
        }
        Status = Status with { Status = Status.LastSuccessAt.HasValue ? "stale" : "unavailable" };
    }
}
