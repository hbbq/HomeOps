namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexAnalyticsObservedState(string Id, string Status, string? Activity);

internal sealed class CodexAnalyticsActivityRecorder(CodexAnalyticsStore store, CodexMonitorCollector monitor)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(1);
    private Dictionary<string, CodexAnalyticsObservedState> previous = [];
    private DateTimeOffset nextSample;
    private DateTimeOffset nextHeartbeat;
    private string? previousCoverage;
    private readonly string generation = Guid.NewGuid().ToString("N");

    internal void Record(DateTimeOffset now)
    {
        if (now < nextSample) return;
        nextSample = now + Interval;

        var snapshot = monitor.Snapshot;
        var source = snapshot?.Sources.FirstOrDefault(source => source.Source == "appServer");
        var fresh = source?.ObservedAt is { } time && now - time <= CodexMonitorCollector.StatusLifetime;
        var observed = fresh && snapshot is not null
            ? snapshot.Threads.Where(thread => thread.ThreadStatus.Evidence is { Source: "appServer", Freshness: "fresh" })
                .Select(thread => new CodexAnalyticsObservedState(thread.Id, thread.ThreadStatus.Value,
                    thread.Activity.Evidence.Source == "appServer" ? thread.Activity.Value : null))
                .ToDictionary(state => state.Id, StringComparer.Ordinal)
            : new Dictionary<string, CodexAnalyticsObservedState>(StringComparer.Ordinal);
        var coverage = fresh ? snapshot!.Coverage.RuntimeComplete ? "complete" : "partial" : "unknown";
        var changes = observed.Values.Where(state => previous.GetValueOrDefault(state.Id) != state)
            .Concat(previous.Keys.Where(id => !observed.ContainsKey(id)).Select(id => new CodexAnalyticsObservedState(id, "unknown", null)))
            .ToArray();

        if (changes.Length > 0 || previousCoverage != coverage || now >= nextHeartbeat)
        {
            // The snapshot is already restricted to the App Server available to Agent Monitor. A sampled transition and
            // heartbeat carry that scope for future reconstruction, including gaps due to process restarts or loss of visibility.
            store.RecordObservedActivity(generation, now, coverage, changes);
            nextHeartbeat = now + Heartbeat;
        }

        previous = observed;
        previousCoverage = coverage;
    }
}
