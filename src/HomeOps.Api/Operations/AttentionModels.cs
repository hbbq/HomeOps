namespace HomeOps.Api.Operations;

internal sealed record AttentionObservation(
    string Rule, string Source, string System, string Entity, string? Project, string Text,
    string Severity, DateTimeOffset Marker, string Signal, string Coverage, int Samples,
    TimeSpan Duration, TimeSpan MaxGap, DateTimeOffset? SourceTime = null, TimeSpan? FreshFor = null)
{
    // Escaping each dimension separately keeps IDs reversible and delimiter-safe.
    internal string Id => $"{Uri.EscapeDataString(Rule)}:{Uri.EscapeDataString(Source)}:{Uri.EscapeDataString(Entity)}";
    internal TimeSpan Validity => FreshFor ?? MaxGap;
    public QuietDeviceEvidence? QuietDevice { get; init; }
}

internal sealed record AttentionIssue(
    string Id, string EpisodeId, string Rule, string Source, string System, string Entity,
    string? Project, string Text, string Severity, DateTimeOffset FirstObservedAt,
    DateTimeOffset ConfirmedAt, DateTimeOffset LastObservedAt, string Coverage,
    DateTimeOffset? SourceTime, DateTimeOffset? FirstRecoveryAt, string Freshness = "unknown");

internal sealed record AttentionCoverage(
    string Rule, string Source, string Entity, string Status, bool Pending, DateTimeOffset? LastObservedAt, string Freshness);

internal sealed record AttentionProjection(
    IReadOnlyList<AttentionIssue> Issues, bool Complete, int Total,
    IReadOnlyList<AttentionCoverage> Coverage, IReadOnlyList<OperationsEvent> Transitions)
{
    public IReadOnlyList<OperationsEvent> Activity { get; init; } = [];
}

// Only the allowlisted display evidence and temporal markers enter the checkpoint.
internal sealed record AttentionEpisode(
    AttentionIssue Opening, int ActivationSamples, AttentionIssue Latest,
    DateTimeOffset? FirstRecoveryAt = null, DateTimeOffset? RecoveredAt = null, int RecoverySamples = 0);

internal sealed record AttentionPending(DateTimeOffset FirstAt, int Samples);
internal sealed record AttentionEntry(
    AttentionObservation Observation, DateTimeOffset? LastValidAt, DateTimeOffset? InterruptedAt,
    AttentionPending? Pending, AttentionEpisode? Active, DateTimeOffset? LastPresentAt = null);

internal sealed record AttentionCheckpoint(
    int Version, Dictionary<string, AttentionEntry> Entries, Dictionary<string, DateTimeOffset> Attempts,
    List<AttentionEpisode> Closed)
{
    internal static AttentionCheckpoint Empty() => new(1, new(), new(), []);
}
