using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class OddmintBusinessOptions : OperationsSourceOptions
{
    public string Url { get; set; } = "";
    public string HistoryPath { get; set; } = "App_Data/operations/oddmint-business-v1.json";
}

internal sealed class OddmintBusinessSource(IOptions<OperationsOptions> settings, IWebHostEnvironment environment,
    IHttpClientFactory clients, TimeProvider clock, ILogger<OddmintBusinessSource> logger) : IOperationsSource
{
    private const int MaximumBytes = 768 * 1024;
    private readonly OddmintBusinessOptions options = settings.Value.OddmintBusiness;
    private readonly OddmintBusinessHistory history = new(settings.Value.OddmintBusiness.HistoryPath,
        environment.ContentRootPath, logger);

    public string Key => "oddmintBusiness";
    public OperationsSourceOptions Options => options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Url)) return new(null, null, NotConfigured: true);
        if (BqServiceEvidence.LocalEndpoint(options.Url) is not { Query.Length: 0, Fragment.Length: 0 } endpoint)
        {
            throw new InvalidDataException("Oddmint business telemetry requires a loopback HTTP(S) URL.");
        }

        using var client = clients.CreateClient("OperationsOddmint");
        using var response = await client.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumBytes)
        {
            throw new InvalidDataException("Oddmint business snapshot exceeds the size limit.");
        }

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken)) != 0)
        {
            if (buffer.Length + count > MaximumBytes)
            {
                throw new InvalidDataException("Oddmint business snapshot exceeds the size limit.");
            }
            buffer.Write(chunk, 0, count);
        }

        using var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
            new JsonDocumentOptions { MaxDepth = 20 });
        var now = clock.GetUtcNow();
        return Project(document.RootElement, now, TimeSpan.FromSeconds(Math.Max(1, options.StaleAfterSeconds)), history);
    }

    internal static OperationsReading Project(JsonElement snapshot, DateTimeOffset now, TimeSpan staleAfter,
        OddmintBusinessHistory history)
    {
        if (!OperationsJson.Required(snapshot, "schemaVersion", JsonValueKind.Number).TryGetInt32(out var version) ||
            version != 1)
        {
            throw new InvalidDataException("Unsupported Oddmint business snapshot schema.");
        }

        var observedAt = OperationsJson.ObservationTime(snapshot, "observedAt", now);
        var stale = now - observedAt > staleAfter;
        var demo = snapshot.TryGetProperty("isDemo", out var mode) ? mode.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException("Invalid Oddmint business demo indicator.")
        } : throw new InvalidDataException("Oddmint business snapshot is missing its demo indicator.");

        if (demo)
        {
            return new(new OddmintBusinessData(1, true, null, null, null, null, null, null, null, [], []),
                observedAt, ChangeKey: "demo");
        }

        var hq = OddmintBusinessProjection.Section(snapshot, "hq");
        var operations = OddmintBusinessProjection.Section(snapshot, "operations");
        var commercial = OddmintBusinessProjection.Section(snapshot, "commercial");
        var sources = OddmintBusinessProjection.Section(snapshot, "sources");
        var content = OddmintBusinessProjection.Section(snapshot, "content");
        var finance = OddmintBusinessProjection.Section(snapshot, "finance");
        var quant = OddmintBusinessProjection.Section(snapshot, "quant");
        if (hq is null && operations is null && commercial is null && sources is null && content is null &&
            finance is null && quant is null)
        {
            throw new InvalidDataException("Oddmint business snapshot contains no supported sections.");
        }

        var activity = OddmintBusinessProjection.Events(snapshot, observedAt, now);
        var summary = new OddmintBusinessHour(observedAt, Count(hq, "working"), Count(hq, "queued"),
            Count(operations, "ready"), Count(operations, "waiting"), Count(operations, "blocked"),
            Count(operations, "ownerDecisions"), Count(operations, "activeInitiatives"), Count(quant, "activeExperiments"));
        var observed = stale || !summary.HasMetrics()
            ? null : summary;
        var trend = history.Observe(observed, now);
        var changeKey = JsonSerializer.Serialize(summary with { ObservedAt = default }) + "|" + activity.FirstOrDefault()?.Id;
        var data = new OddmintBusinessData(1, false, hq, operations, commercial, sources, content, finance, quant, trend, activity);
        return new(data, observedAt, changeKey, Events: stale ? null : activity);
    }

    private static int? Count(JsonElement? section, string property) =>
        section is { } value && value.TryGetProperty(property, out var count)
            && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var result) && result >= 0 ? result : null;
}

internal sealed record OddmintBusinessData(int SchemaVersion, bool IsDemo, JsonElement? Hq, JsonElement? Operations,
    JsonElement? Commercial, JsonElement? Sources, JsonElement? Content, JsonElement? Finance,
    JsonElement? Quant, IReadOnlyList<OddmintBusinessHour> History, IReadOnlyList<OperationsEvent> RecentEvents);
