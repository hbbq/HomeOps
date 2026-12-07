using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class CodexCapacityOptions : OperationsSourceOptions
{
    public CodexCapacityOptions()
    {
        IntervalSeconds = 120;
        TimeoutSeconds = 38;
        StaleAfterSeconds = 420;
    }

    public bool UseAppServer { get; set; } = true;
    public string ExecutablePath { get; set; } = "";
    public int RpcTimeoutSeconds { get; set; } = 12;
    public string FallbackPath { get; set; } = "../../../AgentController/output/codex-quota-history.jsonl";
    public string HistoryPath { get; set; } = "App_Data/operations/codex-capacity-v1.json";
}

internal sealed record CodexCapacityWindow(string Id, string Label, decimal UsedPercent,
    decimal RemainingPercent, int? WindowMinutes, DateTimeOffset? ResetsAt, long? ResetInSeconds)
{
    internal static long? SecondsUntilReset(DateTimeOffset? resetsAt, DateTimeOffset now) =>
        resetsAt is { } reset ? Math.Max(0, (long)Math.Ceiling((reset - now).TotalSeconds)) : null;
}

internal sealed record CodexCapacityCredits(bool? HasCredits, bool? Unlimited, decimal? Balance);
internal sealed record CodexCapacitySample(string Source, DateTimeOffset CapturedAt,
    IReadOnlyList<CodexCapacityWindow> Windows, CodexCapacityCredits? Credits, int? ResetCreditsAvailable,
    bool? OrdinaryUsageAllowed)
{
    internal string? AccountScope { get; init; }
}
internal interface ICodexCapacityObserver
{
    void Observe(CodexCapacitySample sample);
}
internal sealed record CodexCapacityPoint(DateTimeOffset Timestamp, decimal UsedPercent, string WindowId, string Label)
{
    public DateTimeOffset? ResetsAt { get; init; }
}
internal sealed record CodexCapacityData(string Source, IReadOnlyList<CodexCapacityWindow> Windows,
    IReadOnlyList<CodexCapacityPoint> History, CodexCapacityCredits? Credits, int? ResetCreditsAvailable,
    bool? OrdinaryUsageAllowed)
{
    internal const int WeeklyMinutes = 7 * 24 * 60;

    internal CodexCapacityWindow? WeeklyWindow(DateTimeOffset now) =>
        Windows.Where(window => window.WindowMinutes == WeeklyMinutes)
            .OrderByDescending(window => window.ResetsAt > now)
            .ThenByDescending(window => window.Id is "codex/primary" or "codex/secondary")
            .FirstOrDefault();
}

internal sealed class CodexCapacitySource(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment,
    ICodexAppServer server,
    TimeProvider clock,
    ILogger<CodexCapacitySource> logger,
    ICodexCapacityObserver? observer = null) : IOperationsSource
{
    private readonly CodexCapacityOptions _options = settings.Value.CodexCapacity;
    private readonly CodexCapacityHistory _history = new();
    private IReadOnlyList<CodexCapacityWindow>? _previousLive;
    private bool _historyLoaded;
    private bool _historyDirty;

    public string Key => "codexCapacity";
    public OperationsSourceOptions Options => _options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var sample = await ReadLiveAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var events = Array.Empty<OperationsEvent>();

        if (sample is null)
        {
            _previousLive = null;
            try
            {
                sample = await ReadFallbackAsync(now, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The cached successful result remains usable if the fallback file is missing or unreadable.
            }
            if (sample is null)
            {
                throw new IOException("No Codex capacity sample could be read.");
            }
        }
        else
        {
            events = ObservedChanges(_previousLive, sample.Windows, now);
            _previousLive = sample.Windows;
        }

        observer?.Observe(sample);

        var historyPath = string.IsNullOrWhiteSpace(_options.HistoryPath) ? null :
            Path.GetFullPath(_options.HistoryPath, environment.ContentRootPath);
        if (!_historyLoaded)
        {
            _history.Load(historyPath, now);
            _historyLoaded = true;
        }

        _historyDirty |= _history.Record(sample, now);
        if (_historyDirty && historyPath is not null)
        {
            try
            {
                _history.Save(historyPath);
                _historyDirty = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // History retention must not disable live capacity.
                logger.LogWarning("Could not persist Codex capacity history ({FailureType})", exception.GetType().Name);
            }
        }

        var windows = sample.Windows.Select(window => window with
        {
            ResetInSeconds = CodexCapacityWindow.SecondsUntilReset(window.ResetsAt, now)
        }).ToArray();
        var history = _history.Project(sample.Source, windows, now);
        var data = new CodexCapacityData(sample.Source, windows, history, sample.Credits,
            sample.ResetCreditsAvailable, sample.OrdinaryUsageAllowed);
        return new OperationsReading(data, sample.CapturedAt, SucceededAt: sample.CapturedAt, Events: events);
    }

    private async Task<CodexCapacitySample?> ReadLiveAsync(CancellationToken token)
    {
        try
        {
            var result = await server.ReadRateLimitsAsync(token);
            return result is { } value ? ParseSample(value, clock.GetUtcNow(), "appServer") : null;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or Win32Exception or
            InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private async Task<CodexCapacitySample?> ReadFallbackAsync(DateTimeOffset now, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(_options.FallbackPath))
        {
            return null;
        }
        var path = Path.GetFullPath(_options.FallbackPath, environment.ContentRootPath);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.Position = Math.Max(0, stream.Length - 1024 * 1024);
        var startsMidFile = stream.Position > 0;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (startsMidFile)
        {
            _ = await reader.ReadLineAsync(token);
        }

        CodexCapacitySample? latest = null;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            var sample = ParseFallbackLine(line, now);
            if (sample is not null && (latest is null || sample.CapturedAt > latest.CapturedAt))
            {
                latest = sample;
            }
        }
        return latest;
    }

    internal static CodexCapacitySample? ParseFallbackLine(string line, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            CodexCapacitySample? newest = null;
            foreach (var field in new[] { "before", "after" })
            {
                var reading = Property(root, field);
                var capturedAt = Property(reading, "capturedAt");
                if (capturedAt.ValueKind != JsonValueKind.String || !capturedAt.TryGetDateTimeOffset(out var captured) ||
                    captured > now.AddMinutes(2) || (newest is not null && captured <= newest.CapturedAt))
                {
                    continue;
                }
                newest = ParseSample(Property(reading, "snapshot"), captured, "agentController") ?? newest;
            }
            return newest;
        }
        catch (JsonException)
        {
            // The producer appends to JSONL and the last line may still be in flight.
            return null;
        }
    }

    internal static CodexCapacitySample? ParseSample(JsonElement root, DateTimeOffset capturedAt, string source)
    {
        var windows = new Dictionary<string, CodexCapacityWindow>(StringComparer.Ordinal);
        var buckets = Property(root, "rateLimitsByLimitId");
        if (buckets.ValueKind == JsonValueKind.Object)
        {
            foreach (var bucket in buckets.EnumerateObject().Take(32))
            {
                AddBucket(bucket.Value, bucket.Name);
            }
        }

        // The single-bucket payload is backward-compatible and can duplicate the multi-bucket view.
        var single = Property(root, "rateLimits");
        if (windows.Count == 0)
        {
            AddBucket(single, "codex");
        }
        if (windows.Count == 0)
        {
            return null;
        }

        var credit = Property(single, "credits");
        if (credit.ValueKind != JsonValueKind.Object && buckets.ValueKind == JsonValueKind.Object)
        {
            credit = buckets.EnumerateObject().Select(bucket => Property(bucket.Value, "credits"))
                .FirstOrDefault(item => item.ValueKind == JsonValueKind.Object);
        }

        var hasCredits = Boolean(Property(credit, "hasCredits"));
        var unlimited = Boolean(Property(credit, "unlimited"));
        var balance = Decimal(Property(credit, "balance"));
        var credits = hasCredits is null && unlimited is null && balance is null
            ? null : new CodexCapacityCredits(hasCredits, unlimited, balance);
        var resetAvailable = Integer(Property(Property(root, "rateLimitResetCredits"), "availableCount"));
        return new CodexCapacitySample(source, capturedAt.ToUniversalTime(), windows.Values.Take(32).ToArray(),
            credits, resetAvailable, Boolean(Property(root, "ordinaryUsageAllowed")))
        {
            AccountScope = AccountScope(Text(Property(root, "accountId")))
        };

        void AddBucket(JsonElement bucket, string identifier)
        {
            if (bucket.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var id = Identifier(Text(Property(bucket, "limitId"))) ?? Identifier(identifier);
            if (id is null)
            {
                return;
            }
            var label = Label(Text(Property(bucket, "limitName"))) ?? id;
            foreach (var field in bucket.EnumerateObject().Take(64))
            {
                var windowId = Identifier(field.Name);
                var used = Decimal(Property(field.Value, "usedPercent"));
                if (windowId is null || used is null || used is < 0 or > 1000)
                {
                    continue;
                }
                var windowMinutes = Integer(Property(field.Value, "windowDurationMins"));
                var resetsAt = Epoch(Property(field.Value, "resetsAt"));
                windows.TryAdd($"{id}/{windowId}", new CodexCapacityWindow($"{id}/{windowId}", label,
                    used.Value, Math.Max(0, 100m - used.Value), windowMinutes is > 0 ? windowMinutes : null, resetsAt, null));
            }
        }
    }

    private static string? AccountScope(string? accountId)
    {
        if (accountId is not { Length: > 0 and <= 256 } || accountId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(accountId)) return null;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes("HomeOps/CodexQuota/v1\0" + accountId));
        return "account-" + Convert.ToHexStringLower(digest.AsSpan(0, 12));
    }

    internal static OperationsEvent[] ObservedChanges(IReadOnlyList<CodexCapacityWindow>? previous,
        IReadOnlyList<CodexCapacityWindow> windows, DateTimeOffset now)
    {
        if (previous is null)
        {
            return [];
        }

        var events = new List<OperationsEvent>();
        foreach (var window in windows)
        {
            var before = previous.FirstOrDefault(item => item.Id == window.Id);
            if (before is null)
            {
                continue;
            }
            if (before.ResetsAt is { } reset && reset <= now &&
                window.ResetsAt is { } next && next > reset && window.UsedPercent < before.UsedPercent)
            {
                events.Add(new OperationsEvent($"codex-capacity-reset:{window.Id}:{reset.ToUnixTimeSeconds()}",
                    "codexCapacity", null, "capacityReset", null, now, "info",
                    "Ett Codex-fönster återställdes.", "transition"));
                continue;
            }
            var threshold = before.UsedPercent < 95 && window.UsedPercent >= 95 ? 95 :
                before.UsedPercent < 80 && window.UsedPercent >= 80 ? 80 : 0;
            if (threshold > 0)
            {
                var period = window.ResetsAt?.ToUnixTimeSeconds() ?? now.ToUnixTimeSeconds() / 86400;
                events.Add(new OperationsEvent($"codex-capacity-threshold:{window.Id}:{period}:{threshold}",
                    "codexCapacity", null, "capacityThreshold", null, now, "warning",
                    $"Codex passerade {threshold} % i ett kapacitetsfönster.", "transition"));
            }
        }
        return events.ToArray();
    }

    private static JsonElement Property(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var result) ? result : default;
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool? Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? value.GetBoolean() : null;
    private static int? Integer(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var result) && result >= 0 ? result : null;
    private static decimal? Decimal(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out var result) ? result :
        decimal.TryParse(Text(value), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;
    private static string? Identifier(string? value) => value is { Length: > 0 and <= 48 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') ? value : null;
    private static string? Label(string? value) => value is { Length: > 0 and <= 48 } &&
        value.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' or ' ') ? value.Trim() : null;
    private static DateTimeOffset? Epoch(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var epoch) && epoch is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
}
