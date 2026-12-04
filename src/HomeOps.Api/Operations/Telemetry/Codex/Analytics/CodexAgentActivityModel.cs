namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexAgentInterval(string ThreadId, DateTimeOffset From, DateTimeOffset To, string Kind,
    string Evidence, string? Model, string? Effort, string? TurnId = null, string? Outcome = null);
internal sealed record CodexAgentWindow(DateTimeOffset From, DateTimeOffset To);
internal sealed record CodexAgentEvidence(CodexAgentInterval[] Reconstructed, CodexAgentInterval[] Observed,
    CodexAgentWindow[] ObservedWindows, int UnknownBoundaries, int ObservationGaps);

internal static class CodexAgentActivityModel
{
    internal static CodexAgentEvidence Build(CodexActivityRead data, CodexAnalyticsRange range,
        IReadOnlyDictionary<string, string> filters)
    {
        var selected = data.Threads.Where(thread => MatchesThread(thread, filters))
            .ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var reconstructed = new List<CodexAgentInterval>();
        var unknown = 0;
        foreach (var group in data.Events.Where(row => selected.ContainsKey(row.ThreadId)).GroupBy(row => row.ThreadId))
        {
            var events = group.Select(row => row.Event).OrderBy(row => row.At)
                .ThenBy(row => row.Kind.EndsWith("End", StringComparison.Ordinal) ? 1 : 0)
                .ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
            Reconstruct(group.Key, events, range, reconstructed, ref unknown);
        }
        var filterBySettings = filters.ContainsKey("model") || filters.ContainsKey("effort");
        var observed = new List<CodexAgentInterval>();
        var knownWindows = new List<CodexAgentWindow>();
        var gaps = 0;
        if (!filterBySettings)
            Sample(data, selected, range, observed, knownWindows, ref gaps);

        return new(reconstructed.Where(span => MatchesSettings(span.Model, span.Effort, filters)).ToArray(),
            observed.ToArray(), knownWindows.ToArray(), unknown, gaps);
    }

    private static void Reconstruct(string threadId, CodexActivityLogEvent[] events, CodexAnalyticsRange range,
        List<CodexAgentInterval> output, ref int unknown)
    {
        var pairs = new Dictionary<(string Kind, string Key), CodexActivityLogEvent>();
        var owned = OwnedTurns(events);
        var contexts = events.Where(evt => evt.Kind is "turnContext" or "modelResponse" && evt.TurnId is not null && Confirmed(evt, owned))
            .GroupBy(evt => evt.TurnId!).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        foreach (var evt in events)
        {
            if (!TryBoundary(evt.Kind, out var kind, out var starts)) continue;
            if (!Confirmed(evt, owned))
            {
                if (evt.At >= range.From && evt.At < range.To) unknown++;
                continue;
            }
            var key = kind == "turn" ? evt.TurnId ?? evt.Key : evt.Key;
            var lookup = (kind, key);
            if (starts)
            {
                if (!pairs.TryAdd(lookup, evt) && pairs[lookup].At != evt.At &&
                    evt.At >= range.From && evt.At < range.To)
                    unknown++;
                continue;
            }

            if (!pairs.Remove(lookup, out var begin))
            {
                if (evt.At >= range.From && evt.At < range.To) unknown++;
                continue;
            }
            if (evt.At <= begin.At)
            {
                if (evt.At >= range.From && evt.At < range.To) unknown++;
                continue;
            }

            var turnId = begin.TurnId ?? evt.TurnId;
            var turnSettings = turnId is not null && contexts.TryGetValue(turnId, out var matched)
                ? matched.Where(context => context.At <= evt.At).ToArray() : [];
            // A wait can happen after the context was logged. Multiple differing settings within
            // the enclosing turn leave the wait's attribution unknown.
            var replies = turnSettings.Where(context => context.Kind == "modelResponse").ToArray();
            var model = Consistent(replies.Length == 0 ? turnSettings.Select(context => context.Model).Append(begin.Model).Append(evt.Model) :
                replies.Select(context => context.Model));
            var effort = Consistent(replies.Length == 0 ? turnSettings.Select(context => context.Effort).Append(begin.Effort).Append(evt.Effort) :
                replies.Select(context => context.Effort));
            AddClipped(output, threadId, begin.At, evt.At, range, kind, "reconstructed", model, effort, turnId,
                kind == "turn" ? evt.Evidence : null);
        }
        unknown += pairs.Values.Count(evt => evt.At < range.To);
    }

    internal static HashSet<string> OwnedTurns(IEnumerable<CodexActivityLogEvent> events) => events
        .Where(evt => evt.Kind == "modelResponse" && evt.TurnId is not null && !evt.NeedsOwnedTurn)
        .Select(evt => evt.TurnId!).ToHashSet(StringComparer.Ordinal);

    internal static bool Confirmed(CodexActivityLogEvent evt, HashSet<string> ownedTurns) =>
        !evt.NeedsOwnedTurn || evt.TurnId is { } turn && ownedTurns.Contains(turn);

    private static string? Consistent(IEnumerable<string?> values)
    {
        var known = values.OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return known.Length == 1 ? known[0] : null;
    }

    private static bool TryBoundary(string kind, out string interval, out bool starts)
    {
        starts = kind.EndsWith("Start", StringComparison.Ordinal);
        interval = kind switch
        {
            "turnStart" or "turnEnd" => "turn",
            "agentWaitStart" or "agentWaitEnd" => "agentWait",
            "inputWaitStart" or "inputWaitEnd" => "inputWait",
            "approvalWaitStart" or "approvalWaitEnd" => "approvalWait",
            "modelStart" or "modelEnd" => "model",
            _ => ""
        };
        return interval.Length != 0;
    }

    private static void Sample(CodexActivityRead data, IReadOnlyDictionary<string, CodexActivityThread> selected,
        CodexAnalyticsRange range, List<CodexAgentInterval> output, List<CodexAgentWindow> windows, ref int gaps)
    {
        foreach (var generation in data.Observations.GroupBy(row => (row.Generation, row.Scope)))
        {
            var observations = generation.OrderBy(row => row.At).ToArray();
            var state = new Dictionary<string, CodexAnalyticsObservedState>(StringComparer.Ordinal);
            for (var index = 0; index + 1 < observations.Length; index++)
            {
                var current = observations[index];
                var next = observations[index + 1];
                if (current.Coverage == "unknown") state.Clear();
                foreach (var change in current.Changes)
                {
                    if (!selected.ContainsKey(change.Id)) continue;
                    if (change.Status == "unknown") state.Remove(change.Id);
                    else state[change.Id] = change;
                }

                if (current.At >= range.To || next.At <= range.From) continue;
                if (current.Coverage == "unknown" || next.Coverage == "unknown" ||
                    next.At - current.At > TimeSpan.FromSeconds(75) || state.Count == 0)
                {
                    gaps++;
                    // A missing heartbeat breaks any guarantee that prior state reached the next sample.
                    if (next.At - current.At > TimeSpan.FromSeconds(75)) state.Clear();
                    continue;
                }
                var from = current.At < range.From ? range.From : current.At;
                var to = next.At > range.To ? range.To : next.At;
                if (from >= to) continue;
                windows.Add(new(from, to));
                foreach (var thread in state.Values.Where(value => value.Status == "active"))
                {
                    output.Add(new(thread.Id, from, to, "turn", "observedBetweenSamples", null, null));
                    var waiting = thread.Activity switch
                    {
                        "waitingOnUserInput" => "inputWait",
                        "waitingOnApproval" => "approvalWait",
                        "waitingOnAgent" => "agentWait",
                        _ => null
                    };
                    if (waiting is not null)
                        output.Add(new(thread.Id, from, to, waiting, "observedBetweenSamples", null, null));
                }
            }
        }
        MergeSampleRuns(output);
    }

    private static void MergeSampleRuns(List<CodexAgentInterval> output)
    {
        var grouped = output.GroupBy(span => (span.ThreadId, span.Kind)).ToArray();
        output.Clear();
        foreach (var group in grouped)
        {
            foreach (var span in group.OrderBy(row => row.From))
            {
                if (output.Count > 0 && output[^1] is { } prior && prior.ThreadId == span.ThreadId &&
                    prior.Kind == span.Kind && prior.To == span.From)
                {
                    output[^1] = prior with { To = span.To };
                }
                else output.Add(span);
            }
        }
    }

    private static void AddClipped(List<CodexAgentInterval> output, string threadId, DateTimeOffset start, DateTimeOffset end,
        CodexAnalyticsRange range, string kind, string evidence, string? model, string? effort, string? turnId, string? outcome)
    {
        var from = start < range.From ? range.From : start;
        var to = end > range.To ? range.To : end;
        if (from < to) output.Add(new(threadId, from, to, kind, evidence, model, effort, turnId, outcome));
    }

    internal static bool MatchesThread(CodexActivityThread thread, IReadOnlyDictionary<string, string> filters) =>
        MatchesValue("project", thread.Project, filters) && MatchesValue("role", thread.Role, filters) &&
        MatchesValue("relation", thread.Relation, filters) && MatchesValue("root", thread.RootId, filters) &&
        MatchesValue("session", thread.Id, filters);

    internal static bool MatchesSettings(string? model, string? effort, IReadOnlyDictionary<string, string> filters) =>
        MatchesValue("model", model, filters) && MatchesValue("effort", effort, filters);

    private static bool MatchesValue(string key, string? value, IReadOnlyDictionary<string, string> filters) =>
        !filters.TryGetValue(key, out var requested) || string.Equals(requested, value ?? "unknown", StringComparison.Ordinal);

    internal static IEnumerable<CodexAgentWindow> Union(IEnumerable<CodexAgentWindow> values)
    {
        CodexAgentWindow? open = null;
        foreach (var window in values.OrderBy(window => window.From).ThenBy(window => window.To))
        {
            if (open is null) open = window;
            else if (window.From > open.To)
            {
                yield return open;
                open = window;
            }
            else if (window.To > open.To) open = open with { To = window.To };
        }
        if (open is not null) yield return open;
    }

    internal static double Seconds(IEnumerable<CodexAgentInterval> source, string kind) =>
        source.Where(span => span.Kind == kind).GroupBy(span => span.ThreadId).Sum(group =>
            Union(group.Select(span => new CodexAgentWindow(span.From, span.To))).Sum(span => (span.To - span.From).TotalSeconds));
}
