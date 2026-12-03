namespace HomeOps.Api.Operations;

internal interface IOperationsSource
{
    string Key { get; }
    OperationsSourceOptions Options { get; }
    int IntervalSeconds => Options.IntervalSeconds;
    Task<OperationsReading> ReadAsync(CancellationToken cancellationToken);
}

internal sealed record OperationsReading(
    object? Data,
    DateTimeOffset? ObservedAt,
    string? ChangeKey = null,
    bool IsStale = false,
    DateTimeOffset? SucceededAt = null,
    IReadOnlyList<OperationsEvent>? Events = null,
    IReadOnlyDictionary<string, string>? HealthSignals = null,
    bool NotConfigured = false);

internal sealed record OperationsSourceSnapshot(
    string Status,
    string Availability,
    string Freshness,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastObservationAt,
    DateTimeOffset? LastChangeAt,
    object? Data)
{
    // A successfully read producer heartbeat can itself be stale.
    internal bool SuccessfulStaleRead { get; init; }
}

internal sealed record OperationsSnapshot(
    DateTimeOffset ServerTime,
    IReadOnlyDictionary<string, OperationsSourceSnapshot> Sources,
    IReadOnlyList<OperationsEvent> Activity,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AttentionProjection? Attention = null);
