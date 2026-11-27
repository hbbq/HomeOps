using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class ResidentOperationsOptions : OperationsSourceOptions
{
    public string Path { get; set; } = "";
}

internal sealed class ResidentOperationsSource(
    IOptions<OperationsOptions> settings,
    IWebHostEnvironment environment,
    TimeProvider timeProvider) : IOperationsSource
{
    private const int MaxSnapshotBytes = 512 * 1024;
    private readonly ResidentOperationsOptions options = settings.Value.Resident;
    private readonly ResidentTransitions transitions = new();

    public string Key => "resident";
    public OperationsSourceOptions Options => options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            return new(null, null, NotConfigured: true);
        }

        try
        {
            var path = Path.GetFullPath(options.Path, environment.ContentRootPath);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaxSnapshotBytes)
            {
                throw new InvalidDataException("Resident snapshot exceeds the size limit.");
            }

            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return Project(document.RootElement, timeProvider.GetUtcNow(),
                TimeSpan.FromSeconds(Math.Max(1, options.StaleAfterSeconds)), transitions);
        }
        catch
        {
            transitions.Interrupt();
            throw;
        }
    }

    internal static OperationsReading Project(JsonElement snapshot, DateTimeOffset now, TimeSpan staleAfter,
        ResidentTransitions transitions)
    {
        if (Integer(snapshot, "schemaVersion") != 1)
        {
            throw new InvalidDataException("Unsupported Resident snapshot schema.");
        }

        var observedAt = OperationsJson.ObservationTime(snapshot, "observedAt", now);
        var startedAt = OperationsJson.ObservationTime(snapshot, "startedAt", observedAt);
        if (startedAt > observedAt)
        {
            throw new InvalidDataException("Invalid Resident runtime start time.");
        }

        var today = DateOnly.FromDateTime(observedAt.LocalDateTime);
        var instances = Rows(snapshot, "instances", 128).Select(item => Instance(item, today)).ToArray();
        if (instances.Select(instance => instance.Id).Distinct(StringComparer.Ordinal).Count() != instances.Length)
        {
            throw new InvalidDataException("Duplicate Resident instance identifier.");
        }

        var connectors = Rows(snapshot, "connectors", 128).Select(Connector).ToArray();
        var data = new ResidentData(State(snapshot, "runtimeStatus", "ready", "degraded", "stopped"),
            startedAt, instances.Length, instances.Count(item => item.Enabled),
            instances.Count(item => item.Running), instances, connectors);
        var stale = now - observedAt > staleAfter;
        if (stale)
        {
            transitions.Interrupt();
            return new(data, observedAt, IsStale: true);
        }

        var events = EventRows(snapshot, observedAt, now, instances);
        events.AddRange(transitions.Observe(data, observedAt, now));
        var changeKey = JsonSerializer.Serialize(new
        {
            data.RuntimeStatus, data.ConfiguredCount, data.EnabledCount, data.RunningCount, data.StartedAt,
            Instances = instances,
            Connectors = connectors.Select(item => new { item.Id, item.InstanceId, item.Status, item.Monitoring })
        });
        return new(data, observedAt, ChangeKey: changeKey, Events: events);
    }

    private static ResidentInstance Instance(JsonElement item, DateOnly today)
    {
        var days = item.TryGetProperty("dailyActivity", out _)
            ? Rows(item, "dailyActivity", 7).Select(Day).ToArray() : [];
        return new ResidentInstance(
            Identifier(item, "id"), OperationsJson.RequiredText(item, "name", 64), Flag(item, "enabled"),
            Flag(item, "running"), State(item, "health", "healthy", "degraded", "failed", "disabled", "unknown"),
            State(item, "activity", "idle", "working", "disabled", "unknown"), Timestamp(item, "lastWakeAt"),
            Timestamp(item, "lastSuccessfulWakeAt"), Timestamp(item, "nextWakeAt"), Integer(item, "wakesToday"),
            Integer(item, "wakesSevenDays"), Integer(item, "successfulWakesSevenDays"),
            Integer(item, "failedWakesSevenDays"), Integer(item, "pendingScheduledWakes"),
            Integer(item, "pendingOutputDeliveries"), Integer(item, "queuedWakes"), days)
        {
            TodayTokens = TokenWindow(days, today, 1),
            SevenDayTokens = TokenWindow(days, today, 7)
        };
    }

    private static long? TokenWindow(ResidentDay[] days, DateOnly today, int count)
    {
        var first = today.AddDays(1 - count);
        var window = days.Where(day => day.Date >= first && day.Date <= today).ToArray();
        if (window.Length != count || window.Select(day => day.Date).Distinct().Count() != count)
            return null;

        // Resident reports wake-local input and output, counting cached input inside input.
        // Missing usage or mismatched response counts cannot establish the full window total.
        decimal total = 0;
        foreach (var day in window)
        {
            if (day.ModelCalls is null || day.RecordedModelResponses != day.ModelCalls)
                return null;
            if (day.ModelCalls == 0)
                continue;
            if (day.InputTokens is not { } input || day.OutputTokens is not { } output)
                return null;
            total += (decimal)input + output;
        }
        return total <= long.MaxValue ? (long)total : null;
    }

    private static ResidentDay Day(JsonElement item)
    {
        var date = OperationsJson.RequiredText(item, "date", 10);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var day))
        {
            throw new InvalidDataException("Invalid Resident activity date.");
        }

        return new(day, Integer(item, "wakes"), Integer(item, "successful"), Integer(item, "failed"),
            Integer(item, "unfinished"), Number(item, "durationSeconds"), Integer(item, "modelCalls"),
            Integer(item, "recordedModelResponses"), Integer(item, "inputTokens"), Integer(item, "outputTokens"),
            Integer(item, "cachedInputTokens"));
    }

    private static ResidentConnector Connector(JsonElement item) => new(
        Identifier(item, "id"), item.TryGetProperty("instanceId", out var instance) &&
            instance.ValueKind != JsonValueKind.Null ? Identifier(item, "instanceId") : null,
        State(item, "status", "ready", "failed", "unknown"),
        State(item, "evidence", "startupCheck", "poll"), Timestamp(item, "checkedAt"), Flag(item, "monitoring"));

    private static List<OperationsEvent> EventRows(JsonElement snapshot, DateTimeOffset observedAt,
        DateTimeOffset now, IReadOnlyList<ResidentInstance> instances)
    {
        var events = new List<OperationsEvent>();
        foreach (var item in Rows(snapshot, "events", 64))
        {
            var occurredAt = Timestamp(item, "occurredAt");
            if (occurredAt is null || occurredAt > observedAt || occurredAt < now.AddDays(-1) ||
                !item.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String ||
                !idValue.TryGetGuid(out var id))
            {
                continue;
            }

            var instanceId = Identifier(item, "instanceId");
            var instance = instances.FirstOrDefault(current => current.Id == instanceId);
            if (instance is null)
            {
                continue;
            }

            var type = OperationsJson.RequiredText(item, "type", 32);
            var (message, severity) = type switch
            {
                "wakeCompleted" => ("slutförde ett arbete.", "info"),
                "wakeFailed" => ("hade en misslyckad körning.", "warning"),
                "outputDeliveryFailed" => ("kunde inte leverera en utdata.", "warning"),
                _ => (null, null)
            };
            if (message is not null)
            {
                events.Add(new($"resident:{instanceId}:{type}:{id:D}", "resident", instanceId, type,
                    occurredAt, now, severity!, $"{instance.Name} {message}", "event"));
            }
        }

        return events;
    }

    private static JsonElement.ArrayEnumerator Rows(JsonElement parent, string field, int limit)
    {
        var list = OperationsJson.Required(parent, field, JsonValueKind.Array);
        if (list.GetArrayLength() > limit || list.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object))
        {
            throw new InvalidDataException("Invalid Resident snapshot collection.");
        }

        return list.EnumerateArray();
    }

    private static string Identifier(JsonElement item, string field)
    {
        var value = OperationsJson.RequiredText(item, field, 64);
        return value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
            ? value : throw new InvalidDataException("Invalid Resident identifier.");
    }

    private static string State(JsonElement item, string field, params string[] allowed)
    {
        var value = OperationsJson.RequiredText(item, field, 20);
        return allowed.Contains(value, StringComparer.Ordinal) ? value :
            throw new InvalidDataException("Invalid Resident status.");
    }

    private static bool Flag(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new InvalidDataException("Invalid Resident flag.");

    private static long? Integer(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result) && result >= 0 ? result : null;

    private static double? Number(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var result) && double.IsFinite(result) && result >= 0 ? result : null;

    private static DateTimeOffset? Timestamp(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && (text.EndsWith('Z') || text.Length >= 6 && text[^6] is '+' or '-') &&
        value.TryGetDateTimeOffset(out var timestamp) ? timestamp.ToUniversalTime() : null;
}

internal sealed record ResidentData(string RuntimeStatus, DateTimeOffset StartedAt, int ConfiguredCount,
    int EnabledCount, int RunningCount, ResidentInstance[] Instances, ResidentConnector[] Connectors);
internal sealed record ResidentInstance(string Id, string Name, bool Enabled, bool Running, string Health,
    string Activity, DateTimeOffset? LastWakeAt, DateTimeOffset? LastSuccessfulWakeAt, DateTimeOffset? NextWakeAt,
    long? WakesToday, long? WakesSevenDays, long? SuccessfulWakesSevenDays, long? FailedWakesSevenDays,
    long? PendingScheduledWakes, long? PendingOutputDeliveries, long? QueuedWakes, ResidentDay[] DailyActivity)
{
    public long? TodayTokens { get; init; }
    public long? SevenDayTokens { get; init; }
}
internal sealed record ResidentConnector(string Id, string? InstanceId, string Status, string Evidence,
    DateTimeOffset? CheckedAt, bool Monitoring);
internal sealed record ResidentDay(DateOnly Date, long? Wakes, long? Successful, long? Failed, long? Unfinished,
    double? DurationSeconds, long? ModelCalls, long? RecordedModelResponses, long? InputTokens, long? OutputTokens,
    long? CachedInputTokens);
