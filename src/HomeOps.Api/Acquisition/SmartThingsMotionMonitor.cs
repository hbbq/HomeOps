using System.Text.Json;
using HomeOps.Api.SmartThingsAuth;

namespace HomeOps.Api.Acquisition;

public sealed class SmartThingsMotionMonitor
{
    internal const string ConfigurationSection = "PhysicalDisplay:Presence";
    private const string MotionSuffix = "/motionSensor/motion";
    private readonly object _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly string? _deviceId;
    private readonly string? _pointKey;
    private readonly TimeSpan _offDelay;
    private SmartThingsMotionObservation _observation = new("disabled");
    private DateTimeOffset? _lastRawMotionAt;
    private DateTimeOffset? _lastHistoryMotionAt;
    private DateTimeOffset? _pairedHistoryAt;

    public SmartThingsMotionMonitor(IConfiguration configuration)
    {
        var section = configuration.GetSection(ConfigurationSection);
        if (!bool.TryParse(section["Enabled"], out var enabled) || !enabled)
            return;

        if (!Guid.TryParse(section["SensorDeviceId"], out var id) || id == Guid.Empty ||
            section["SensorPointKey"] is not { Length: > 0 and <= 128 } key ||
            !key.EndsWith(MotionSuffix, StringComparison.Ordinal) ||
            key[..^MotionSuffix.Length] is not { Length: > 0 } component ||
            component.Contains('/') || component.Any(char.IsControl))
        {
            _observation = new("missing", Reason: "invalid-sensor-configuration");
            return;
        }

        _deviceId = id.ToString();
        _pointKey = key;
        _offDelay = TimeSpan.FromSeconds(int.TryParse(section["OffDelaySeconds"], out var delay) && delay > 0
            ? delay : 1800);
        _observation = new("waiting");
    }

    internal bool IsConfigured => _deviceId is not null;

    internal bool Matches(string id) =>
        _deviceId is not null && string.Equals(id, _deviceId, StringComparison.OrdinalIgnoreCase);

    internal SmartThingsMotionObservation Snapshot() => Volatile.Read(ref _observation);

    internal void ObserveStream(SmartThingsStreamEvent item)
    {
        if (item.DeviceId is not { } id || !Matches(id.ToString()) || item.PointKey != _pointKey)
            return;

        var active = item.Value == 1;
        var time = SmartThingsMotionHistory.NormalizeTime(item.ReportedAt ?? item.At, item.At);
        Publish(current => AcceptRaw(current with
        {
            Status = "fresh", Active = active, ConfirmedAt = item.At, Reason = null
        }, active ? time : null, item.At));
    }

    internal Task WaitForChangeAsync(CancellationToken token) => _changed.WaitAsync(token);

    internal void ReportUnavailable(string reason)
    {
        if (IsConfigured)
            Publish(current => current with { Status = "unavailable", Active = null, Reason = reason });
    }

    internal void ReportMissing(string reason)
    {
        if (IsConfigured)
            Publish(current => current with { Status = "missing", Active = null, Reason = reason });
    }

    internal async Task ObserveAsync(HttpClient client, string deviceId, string? locationId,
        IReadOnlyCollection<MeasurementSample> samples, TimeProvider clock, CancellationToken token)
    {
        var sample = samples.FirstOrDefault(point => point.PointKey == _pointKey);
        if (sample?.ConfirmedAt is not { } confirmedAt)
        {
            ReportMissing("motion-point-missing");
            return;
        }

        var rawTime = SmartThingsMotionHistory.NormalizeTime(sample.ProviderReportedAt, confirmedAt);
        var active = sample.Value == 1;
        var rawReceivedAt = clock.GetUtcNow();
        Publish(current => AcceptRaw(current with
        {
            Status = "checking", Active = active, ConfirmedAt = confirmedAt, Reason = "checking-motion-history"
        }, active ? rawTime : null, rawReceivedAt));

        SmartThingsMotionHistoryResult history;
        if (string.IsNullOrWhiteSpace(locationId))
        {
            history = new(null, null, false, "sensor-location-missing");
        }
        else
        {
            history = await SmartThingsMotionHistory.ReadAsync(client, deviceId, locationId, _pointKey!,
                confirmedAt, _offDelay, clock, token);
        }

        var historyReceivedAt = clock.GetUtcNow();
        var reason = history.Reason ?? (rawTime is null ? "motion-timestamp-unavailable" :
            !active && history.LastActiveAt >= rawTime &&
            !(history.LastInactiveAt > history.LastActiveAt) ? "history-ahead-of-inactive-status" : null);
        Publish(current =>
        {
            var updated = AcceptHistory(current, history, historyReceivedAt);
            return current.ConfirmedAt != confirmedAt ? updated : updated with
            {
                Status = reason is null && history.Complete ? "fresh" : "history-unavailable",
                Reason = reason
            };
        });
    }

    private SmartThingsMotionObservation AcceptRaw(SmartThingsMotionObservation current,
        DateTimeOffset? timestamp, DateTimeOffset receivedAt)
    {
        if (timestamp is null || timestamp <= _lastRawMotionAt)
            return current;

        // Pair only across sources. A second timestamp within a single source is still distinct.
        var existingPair = _lastHistoryMotionAt is { } history && _pairedHistoryAt != history &&
            NearlySameEvent(timestamp.Value, history) ? history : (DateTimeOffset?)null;
        _lastRawMotionAt = timestamp;
        _pairedHistoryAt = existingPair;
        return existingPair is null ? AcceptMotion(current, timestamp, receivedAt) : current;
    }

    private SmartThingsMotionObservation AcceptHistory(SmartThingsMotionObservation current,
        SmartThingsMotionHistoryResult history, DateTimeOffset receivedAt)
    {
        if (history.ActiveTimes is not { Length: > 0 } times)
            return current;

        if (_lastRawMotionAt is { } raw && _pairedHistoryAt is null)
        {
            // SmartThings stamps the same state transition a few milliseconds apart in status
            // and history. Pair the nearest candidate so other history events can still retrigger.
            _pairedHistoryAt = times
                .Where(time => NearlySameEvent(time, raw))
                .OrderBy(time => (time - raw).Duration())
                .Select(time => (DateTimeOffset?)time).FirstOrDefault();
        }

        var newest = times.Where(time => (_lastHistoryMotionAt is null || time > _lastHistoryMotionAt) &&
            time != _pairedHistoryAt).Select(time => (DateTimeOffset?)time).Max();
        if (_lastHistoryMotionAt is null || history.LastActiveAt > _lastHistoryMotionAt)
            _lastHistoryMotionAt = history.LastActiveAt;
        return AcceptMotion(current, newest, receivedAt);
    }

    private static bool NearlySameEvent(DateTimeOffset left, DateTimeOffset right) =>
        (left - right).Duration() <= TimeSpan.FromMilliseconds(100);

    private static SmartThingsMotionObservation AcceptMotion(SmartThingsMotionObservation current,
        DateTimeOffset? timestamp, DateTimeOffset receivedAt) =>
        timestamp is not null && (current.LastMotionAt is null || timestamp > current.LastMotionAt)
            ? current with { LastMotionAt = timestamp, LastMotionReceivedAt = receivedAt }
            : current;

    private void Publish(Func<SmartThingsMotionObservation, SmartThingsMotionObservation> update)
    {
        lock (_gate)
        {
            var next = update(_observation);
            if (next == _observation)
                return;
            Volatile.Write(ref _observation, next);
            if (_changed.CurrentCount == 0)
                _changed.Release();
        }
    }
}

internal sealed record SmartThingsMotionObservation(
    string Status, bool? Active = null, DateTimeOffset? ConfirmedAt = null,
    DateTimeOffset? LastMotionAt = null, DateTimeOffset? LastMotionReceivedAt = null, string? Reason = null);

internal static class SmartThingsMotionHistory
{
    private const int PageSize = 100;
    private const long MaximumBodyBytes = 256 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumClockSkew = TimeSpan.FromSeconds(5);

    internal static async Task<SmartThingsMotionHistoryResult> ReadAsync(HttpClient client, string deviceId,
        string locationId, string pointKey, DateTimeOffset confirmedAt, TimeSpan offDelay,
        TimeProvider clock, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            // Fixed configured API origin and fixed endpoint. Paging URLs are never followed.
            var path = $"history/devices?deviceId={Uri.EscapeDataString(deviceId)}&locationId={Uri.EscapeDataString(locationId)}&limit={PageSize}&oldestFirst=false";
            using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return Failed(response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    ? "motion-history-authorization" : "motion-history-unavailable");

            await response.Content.LoadIntoBufferAsync(MaximumBodyBytes, timeout.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var json = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 16 }, timeout.Token);
            return Parse(json.RootElement, deviceId, pointKey, confirmedAt - offDelay, clock.GetUtcNow());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Failed("motion-history-timeout");
        }
        catch (SmartThingsAuthorizationRequiredException)
        {
            return Failed("motion-history-authorization");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or InvalidOperationException)
        {
            return Failed("motion-history-unavailable");
        }
    }

    internal static SmartThingsMotionHistoryResult Parse(JsonElement root, string deviceId, string pointKey,
        DateTimeOffset cutoff, DateTimeOffset receivedAt)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > PageSize)
            return Failed("invalid-motion-history");

        var hasNext = false;
        if (root.TryGetProperty("_links", out var links))
        {
            if (links.ValueKind != JsonValueKind.Object)
                return Failed("invalid-motion-history");
            if (links.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null)
            {
                if (Text(next, "href") is not { Length: > 0 })
                    return Failed("invalid-motion-history");
                hasNext = true;
            }
        }

        DateTimeOffset? lastActive = null, lastInactive = null, previousTime = null;
        var activeTimes = new List<DateTimeOffset>();
        var ordered = true;
        var malformedMotion = false;
        foreach (var item in items.EnumerateArray())
        {
            var time = NormalizeTime(SmartThingsContactHistory.Timestamp(item), receivedAt);
            if (time is null || time > previousTime)
                ordered = false;
            previousTime = time;

            if (!string.Equals(Text(item, "deviceId"), deviceId, StringComparison.OrdinalIgnoreCase) ||
                Text(item, "capability") != "motionSensor" || Text(item, "attribute") != "motion" ||
                Text(item, "component") is not { } component || pointKey != $"{component}/motionSensor/motion")
                continue;

            if (time is null || Text(item, "value") is not ("active" or "inactive"))
            {
                malformedMotion = true;
                continue;
            }

            if (Text(item, "value") == "active")
            {
                activeTimes.Add(time.Value);
                if (lastActive is null || time > lastActive)
                    lastActive = time;
            }
            if (Text(item, "value") == "inactive" && (lastInactive is null || time > lastInactive))
                lastInactive = time;
        }

        // A full page without a cursor is treated as potentially truncated.
        var exhausted = !hasNext && items.GetArrayLength() < PageSize;
        var complete = !malformedMotion && (exhausted || ordered && previousTime <= cutoff);
        var reason = malformedMotion ? "invalid-motion-history" : complete ? null : "motion-history-coverage-incomplete";
        return new(lastActive, lastInactive, complete, reason, activeTimes.ToArray());
    }

    internal static DateTimeOffset? NormalizeTime(DateTimeOffset? providerTime, DateTimeOffset receivedAt) =>
        providerTime is { } time && time <= receivedAt + MaximumClockSkew
            ? DateTimeOffset.FromUnixTimeMilliseconds(time.ToUnixTimeMilliseconds())
            : null;

    private static SmartThingsMotionHistoryResult Failed(string reason) => new(null, null, false, reason);

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record SmartThingsMotionHistoryResult(DateTimeOffset? LastActiveAt, DateTimeOffset? LastInactiveAt,
    bool Complete, string? Reason, DateTimeOffset[]? ActiveTimes = null);
