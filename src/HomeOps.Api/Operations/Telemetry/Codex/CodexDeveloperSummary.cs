namespace HomeOps.Api.Operations.Telemetry.Codex;

internal interface ICodexDeveloperSummarySource
{
    CodexDeveloperSummary ReadDeveloperSummary(DateTimeOffset now);
}

// This is the entire Codex Monitor contract for Developer Overview and the LAN receiver.
internal sealed record CodexDeveloperSummary(int? ActiveSessions, int? ActiveAgents, int? InputSessions,
    string Coverage, DateTimeOffset? ObservedAt, DateTimeOffset? FreshUntil)
{
    internal static readonly CodexDeveloperSummary Unknown = new(null, null, null, "unknown", null, null);

    // Check runtime freshness on the host. Browser expiry is longer than the ordinary
    // display feed interval so an otherwise healthy ten-second poll does not flicker.
    internal CodexDeveloperSummary At(DateTimeOffset now) =>
        ObservedAt is { } at && now >= at && now - at < CodexMonitorCollector.StatusLifetime
            ? this
            : Unknown with { ObservedAt = ObservedAt };
}

internal sealed record CodexSummaryCounts(int ActiveSessions, int ActiveAgents, int InputSessions, bool IdentityComplete)
{
    internal static CodexSummaryCounts Count(IEnumerable<CodexLiveThread> threads)
    {
        var unique = threads.DistinctBy(thread => thread.Id).ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        HashSet<string> activeRoots = new(StringComparer.Ordinal);
        HashSet<string> inputRoots = new(StringComparer.Ordinal);
        var agents = 0;
        var complete = true;
        foreach (var thread in unique.Values)
        {
            if (thread.ThreadStatus.Value != "active") continue;

            var needsInput = thread.Activity.Value is "waitingOnUserInput" or "waitingOnApproval";
            if (thread.Relation == "subagent") agents++;

            var owner = FindRoot(thread, unique);
            if (owner is null)
            {
                complete = false;
                continue;
            }

            if (thread.Id == owner || thread.Relation == "subagent") activeRoots.Add(owner);
            if (needsInput) inputRoots.Add(owner);
        }

        return new(activeRoots.Count, agents, inputRoots.Count, complete);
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
            complete ? "observedScope" : "partial", at, at.AddSeconds(18));

        int? Report(int count) => count > 0 || complete ? count : null;
    }
}
