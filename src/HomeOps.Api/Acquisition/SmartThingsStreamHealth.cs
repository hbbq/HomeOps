using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

internal sealed record SmartThingsDeviceActivity(int DeviceId, DateTimeOffset? LastMeasurementAt,
    bool Expected, bool Quiet, int[] UnobservedPointIds);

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

internal sealed record StreamPoint(int DeviceId, int PointId, string SourceDeviceId, string Key);

internal sealed class SmartThingsStreamHealth(TimeProvider clock, IOptions<SmartThingsOptions> options,
    AcquisitionHealthMonitor health)
{
    private readonly object _gate = new();
    private SmartThingsStreamDiagnostics _state = new(clock.GetUtcNow());
    private StreamPoint[] _points = [];
    private readonly Dictionary<MeasurementIdentity, DateTimeOffset> _seen = [];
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
                    var last = group.Max(p => _seen.TryGetValue(new(p.SourceDeviceId, p.Key), out var at)
                        ? at : (DateTimeOffset?)null);
                    return new SmartThingsDeviceActivity(group.Key, last, expected,
                        expected && now - (last ?? _state.StartedAt) >= _quiet,
                        group.Where(p => !_seen.ContainsKey(new(p.SourceDeviceId, p.Key))).Select(p => p.PointId).ToArray());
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
                _seen[new(item.DeviceId!.Value.ToString(), item.PointKey!)] = at;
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
