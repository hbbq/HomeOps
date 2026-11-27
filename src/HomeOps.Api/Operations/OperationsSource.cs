namespace HomeOps.Api.Operations;

internal interface IOperationsSource
{
    string Key { get; }
    OperationsSourceOptions Options { get; }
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
    object? Data);

internal sealed record OperationsSnapshot(
    DateTimeOffset ServerTime,
    IReadOnlyDictionary<string, OperationsSourceSnapshot> Sources,
    IReadOnlyList<OperationsEvent> Activity);
