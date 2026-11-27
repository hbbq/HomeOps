using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class OverviewSelection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly OverviewSelection Default = new(LoadManifest());
    private readonly Dictionary<(string Source, string Type), EventRule[]> _rules;
    private readonly TimeSpan _maxAge;
    private readonly HashSet<string> _attentionRules;

    private OverviewSelection(byte[] json)
    {
        ManifestJson = json;
        var manifest = JsonSerializer.Deserialize<Manifest>(json, Json)
            ?? throw new InvalidDataException("Overview information manifest is missing.");
        if (manifest.SchemaVersion != 1 || manifest.Events is null ||
            manifest.Settings?.ActivityMaxAgeHours is not (> 0 and <= 720))
        {
            throw new InvalidDataException("Overview information manifest has an unsupported schema.");
        }

        _maxAge = TimeSpan.FromHours(manifest.Settings.ActivityMaxAgeHours);
        _attentionRules = manifest.Entries.Where(entry => entry.Category == "V")
            .SelectMany(entry => (entry.Rules ?? []).Append(entry.Id))
            .Where(rule => rule != "all" && !rule.Contains('/')).ToHashSet(StringComparer.Ordinal);
        _rules = manifest.Events.GroupBy(rule => (rule.Source, rule.Type))
            .ToDictionary(group => group.Key, group => group.ToArray());
    }

    internal byte[] ManifestJson { get; }

    internal bool IncludesRule(string rule) => _attentionRules.Contains(rule);

    internal bool Includes(OperationsEvent item) =>
        !item.Id.StartsWith("oddmint-business:quant-", StringComparison.OrdinalIgnoreCase) &&
        _rules.TryGetValue((item.Source, item.Type), out var rules) &&
        rules.Any(rule =>
            (rule.IdPrefixes is null || rule.IdPrefixes.Any(prefix => item.Id.StartsWith(prefix, StringComparison.Ordinal))) &&
            (rule.Projects is null || rule.Projects.Contains(item.Project, StringComparer.Ordinal)));

    internal bool InWindow(OperationsEvent item, DateTimeOffset now) => item.DisplayTime >= now - _maxAge;

    private static byte[] LoadManifest()
    {
        using var stream = typeof(OverviewSelection).Assembly.GetManifestResourceStream("OverviewInformationManifest")
            ?? throw new InvalidDataException("The Overview manifest resource is missing.");
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    private sealed record Manifest(int SchemaVersion, EventRule[] Events, PresentationSettings Settings, Entry[] Entries);
    private sealed record Entry(string Id, string Category, string[]? Rules);
    private sealed record PresentationSettings(int ActivityMaxAgeHours);
    private sealed record EventRule(string Source, string Type, string[]? IdPrefixes, string[]? Projects);
}
