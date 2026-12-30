using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

internal sealed record SmartThingsDeviceActivity(int DeviceId, DateTimeOffset? LastMeasurementAt,
    bool Expected, bool Quiet, int[] UnobservedPointIds, string? DeviceName = null,
    DateTimeOffset? LastChangeAt = null, StreamChange? Battery = null);

internal sealed record SmartThingsStreamDiagnostics(DateTimeOffset StartedAt)
{
    public bool Connected => ConnectedSince.HasValue;
    public DateTimeOffset? ConnectedSince { get; init; }
    public DateTimeOffset? DisconnectedSince { get; init; } = StartedAt;
    public DateTimeOffset? LastConnectedAt { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }
    public DateTimeOffset? LastFrameAt { get; init; }
    public DateTimeOffset? LastMeasurementAt { get; init; }
    public DateTimeOffset? AuthenticationExpiresAt { get; init; }
    public DateTimeOffset? AuthenticationFailureSince { get; init; }
    public DateTimeOffset? ParserFailureSince { get; init; }
    public DateTimeOffset? MappingFailureSince { get; init; }
    public DateTimeOffset? StorageFailureSince { get; init; }
    public string? Fault { get; init; }
    public long ReconnectCount { get; init; }
    public long Frames { get; init; }
    public long Measurements { get; init; }
    public long ParserErrors { get; init; }
    public long MappingErrors { get; init; }
    public long StorageErrors { get; init; }
    public long StaleEvents { get; init; }
    public long UnsupportedEvents { get; init; }
    public string[] UnsupportedCapabilities { get; init; } = [];
    public IReadOnlyList<SmartThingsDeviceActivity> Devices { get; init; } = [];
}

internal sealed record StreamChange(decimal Value, DateTimeOffset Timestamp);
internal sealed record StreamPoint(int DeviceId, int PointId, string SourceDeviceId, string Key,
    string? DeviceName = null, DateTimeOffset? MonitoringSince = null,
    DateTimeOffset? ReceivedAt = null, StreamChange? Change = null);

internal sealed class SmartThingsStreamHealth(TimeProvider clock, IOptions<SmartThingsOptions> options,
    AcquisitionHealthMonitor health)
{
    private readonly object _gate = new();
    private SmartThingsStreamDiagnostics _state = new(clock.GetUtcNow());
    private StreamPoint[] _points = [];
    private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);
    private readonly TimeSpan _quiet = TimeSpan.FromHours(options.Value.DeviceQuietHours);

    internal SmartThingsStreamDiagnostics Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _state with
            {
                UnsupportedCapabilities = _unsupported.Order().ToArray(),
                Devices = _points.GroupBy(p => p.DeviceId).Select(group =>
                {
                    // Outlets can stay at the same wattage indefinitely. Only flag devices
                    // with a temperature reporting capability for extended radio silence.
                    var expected = group.Any(p => p.Key.EndsWith("/temperatureMeasurement/temperature", StringComparison.Ordinal));
                    // Device receipt is the maximum persisted point receipt, never a raw change time.
                    var last = group.Max(p => p.ReceivedAt);
                    var device = group.First();
                    var battery = group.Where(p => p.Key.EndsWith("/battery/battery", StringComparison.Ordinal))
                        .Select(p => p.Change).OrderByDescending(c => c?.Timestamp).FirstOrDefault();
                    return new SmartThingsDeviceActivity(group.Key, last, expected,
                        expected && now - (last ?? device.MonitoringSince ?? _state.StartedAt) >= _quiet,
                        group.Where(p => p.ReceivedAt == null).Select(p => p.PointId).ToArray(),
                        device.DeviceName, group.Max(p => p.Change?.Timestamp), battery);
                }).ToArray()
            };
        }
    }

    internal void SetPoints(StreamPoint[] points)
    {
        lock (_gate) _points = points.Select(p => p with { SourceDeviceId = p.SourceDeviceId.ToLowerInvariant() }).ToArray();
    }

    internal void Apply(SmartThingsStreamEvent item)
    {
        lock (_gate)
        {
            var s = _state;
            var at = item.At;
            if (item.Kind == "unsupported" && _unsupported.Count < 32 && item.PointKey is { Length: <= 96 } key &&
                key.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
                _unsupported.Add(key);
            _state = item.Kind switch
            {
                "attempt" => s with { LastAttemptAt = at, ReconnectCount = s.ReconnectCount + (s.LastAttemptAt.HasValue ? 1 : 0) },
                "authorized" => s with { AuthenticationExpiresAt = item.ExpiresAt },
                "connected" => s with { ConnectedSince = at, LastConnectedAt = at, DisconnectedSince = null,
                    AuthenticationFailureSince = null, Fault = null },
                "frame" => s with { LastFrameAt = at, Frames = s.Frames + 1 },
                "parse-error" or "invalid" => s with { ParserErrors = s.ParserErrors + 1, ParserFailureSince = s.ParserFailureSince ?? at },
                "unmapped" => s with { MappingErrors = s.MappingErrors + 1, MappingFailureSince = s.MappingFailureSince ?? at },
                "unsupported" => s with { UnsupportedEvents = s.UnsupportedEvents + 1 },
                "stale" => s with { StaleEvents = s.StaleEvents + 1 },
                "stored" => s with { LastMeasurementAt = at, Measurements = s.Measurements + 1,
                    ParserFailureSince = null, MappingFailureSince = null, StorageFailureSince = null },
                "storage" => s with { StorageErrors = s.StorageErrors + 1, StorageFailureSince = s.StorageFailureSince ?? at },
                _ => s
            };
            if (item.Kind == "stored")
            {
                var sourceId = item.DeviceId!.Value.ToString();
                var index = Array.FindIndex(_points, p => p.SourceDeviceId == sourceId && p.Key == item.PointKey);
                if (index >= 0)
                {
                    var point = _points[index];
                    _points[index] = point with { ReceivedAt = at,
                        Change = item.Value is decimal value && point.Change?.Value != value
                            ? new StreamChange(value, item.ReportedAt ?? at) : point.Change };
                }
            }
            if (item.Kind is "stored" or "connected" or "attempt" or "storage")
                health.StreamUpdate(_state, item);
        }
    }

    internal void Disconnect(string fault, DateTimeOffset now)
    {
        lock (_gate)
        {
            _state = _state with
            {
                ConnectedSince = null, DisconnectedSince = _state.DisconnectedSince ?? now, Fault = fault,
                AuthenticationFailureSince = fault == "authorization"
                    ? _state.AuthenticationFailureSince ?? now : _state.AuthenticationFailureSince
            };
            health.StreamUpdate(_state, new("disconnect", now));
        }
    }
}
