namespace HomeOps.Api.Operations.Telemetry.Codex;

internal interface ICodexDeveloperSummarySource
{
    CodexDeveloperSummary ReadDeveloperSummary(DateTimeOffset now);
}

internal sealed record CodexDeveloperSummary(int? ActiveSessions, int? ActiveAgents, int? InputSessions,
    string Coverage, DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil)
{
    internal static readonly CodexDeveloperSummary Unknown = new(null, null, null, "unknown", null, null);

    internal CodexWaitingSession[] WaitingSessions { get; init; } = [];

    // Check runtime freshness on the host. Browser expiry is longer than the ordinary
    // display feed interval so an otherwise healthy ten-second poll does not flicker.
    internal CodexDeveloperSummary At(DateTimeOffset now) =>
        ObservedAt is { } at && now >= at && now - at < CodexMonitorCollector.StatusLifetime
            ? this
            : Unknown with { ObservedAt = ObservedAt };
}

internal sealed record CodexWaitingSession(string? Title, string? Project, DateTimeOffset? WaitingSince);

internal sealed record CodexSummaryCounts(int ActiveSessions, int ActiveAgents, CodexWaitingSession[] WaitingSessions,
    bool IdentityComplete)
{
    internal int InputSessions => WaitingSessions.Length;

    internal static CodexSummaryCounts Count(IEnumerable<CodexLiveThread> threads)
    {
        var unique = threads.DistinctBy(thread => thread.Id).ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        HashSet<string> activeRoots = new(StringComparer.Ordinal);
        Dictionary<string, DateTimeOffset?> inputRoots = new(StringComparer.Ordinal);
        var agents = 0;
        var complete = true;
        foreach (var thread in unique.Values)
        {
            if (thread.ThreadStatus.Value != "active") continue;

            if (thread.Relation == "subagent") agents++;

            var owner = FindRoot(thread, unique);
            if (owner is null)
            {
                complete = false;
                continue;
            }

            if (thread.Id == owner || thread.Relation == "subagent") activeRoots.Add(owner);
            if (thread.Activity.Value is "waitingOnUserInput" or "waitingOnApproval")
            {
                // The first outstanding request determines a session's wait time. An undated request makes it unknown.
                var since = WaitingSince(thread);
                if (inputRoots.TryGetValue(owner, out var previous) && (previous is null || previous < since))
                    since = previous;
                inputRoots[owner] = since;
            }
        }

        var waitingSessions = inputRoots.OrderBy(item => !item.Value.HasValue).ThenBy(item => item.Value)
            .ThenBy(item => item.Key, StringComparer.Ordinal).Select(item => WaitingSession(unique[item.Key], item.Value)).ToArray();
        return new(activeRoots.Count, agents, waitingSessions, complete);
    }

    private static DateTimeOffset? WaitingSince(CodexLiveThread thread) =>
        thread.Activity.Evidence is { Freshness: "fresh", EventAt: { } since, ObservedAt: { } at } &&
        since <= at && (thread.CreatedAt is not { } createdAt || since >= createdAt) ? since : null;

    private static CodexWaitingSession WaitingSession(CodexLiveThread root, DateTimeOffset? since)
    {
        var title = root.Title is { Evidence.Source: "appServer" or "sqlite" or "sessionIndex" } named
            ? CodexMonitorProjects.SafeText(named.Value, 160) : null;
        var project = root.Project is { } label && label.IndexOfAny(['/', '\\', ':']) < 0
            ? CodexMonitorProjects.SafeText(label, 64) : null;
        return new(title, project, since);
    }

    private static string? FindRoot(CodexLiveThread thread, Dictionary<string, CodexLiveThread> unique)
    {
        for (var depth = 0; depth < 64; depth++)
        {
            if (thread.ParentId is null) return thread.Relation == "root" ? thread.Id : null;
            if (!unique.TryGetValue(thread.ParentId, out var owner)) return null;
            thread = owner;
        }

        return null;
    }

    internal CodexDeveloperSummary ForDeveloper(CodexSourceHealth? runtime, bool connected, bool metadataComplete)
    {
        if (!connected || runtime?.ObservedAt is not { } at || runtime.State is "stale" or "unavailable")
            return CodexDeveloperSummary.Unknown with { ObservedAt = runtime?.ObservedAt };

        var complete = runtime.State == "healthy" && metadataComplete && IdentityComplete;
        return new(Report(ActiveSessions), Report(ActiveAgents), Report(InputSessions),
            complete ? "observedScope" : "partial", at, at.AddSeconds(18)) { WaitingSessions = WaitingSessions };

        int? Report(int count) => count > 0 || complete ? count : null;
    }
}
