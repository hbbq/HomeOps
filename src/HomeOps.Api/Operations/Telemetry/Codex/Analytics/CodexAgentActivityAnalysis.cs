using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexAgentConcurrency(double CoveredSeconds, double? AverageParents, double? AverageSubagents,
    int? PeakParents, int? PeakSubagents);
internal sealed record CodexAgentActivityTotals(double CoveredSeconds, double? AverageParents, double? AverageSubagents,
    int? PeakParents, int? PeakSubagents, double? TurnSeconds, double? AgentWaitSeconds, double? InputWaitSeconds,
    double? ApprovalWaitSeconds, double? ModelSeconds, long? ModelResponses, double? ParentAgentWaitSeconds);
internal sealed record CodexAgentActivityBucket(DateTimeOffset From, DateTimeOffset To,
    CodexAgentConcurrency Reconstructed, CodexAgentConcurrency Observed);
internal sealed record CodexAgentActivityGroup(string Dimension, string Key, double? TurnSeconds,
    double? AgentWaitSeconds, double? InputWaitSeconds, double? ApprovalWaitSeconds, double? ModelSeconds);
internal sealed record CodexAgentActivityRoot(string Id, string? Project, DateTimeOffset? CreatedAt,
    double? TurnSeconds, double? SubagentSeconds, double? ElapsedSeconds, double? SubagentShare);
internal sealed record CodexAgentActivitySlots(double CoveredSeconds, double? UsedSlotSeconds,
    double? AvailableSlotSeconds, double? Utilization);
internal sealed record CodexAgentActivityReport(CodexAnalyticsRange Range, CodexActivityCoverage Coverage,
    CodexAgentActivityTotals Reconstructed, CodexAgentActivityTotals Observed, IReadOnlyList<CodexAgentActivityBucket> Series,
    IReadOnlyList<CodexAgentActivityGroup> Groups, IReadOnlyList<CodexAgentDelegationCategory> Delegations,
    IReadOnlyList<CodexAgentActivityRoot> Roots, int UnknownEvents, CodexAgentActivitySlots Slots,
    int ObservationGaps, int SpawnCount, int FollowupCount);
internal sealed record CodexAgentTimelineEvent(DateTimeOffset At, string Kind, string? RelatedId);
internal sealed record CodexAgentTimelineTrack(CodexActivityThread Thread, int Depth,
    IReadOnlyList<CodexAgentInterval> Intervals, IReadOnlyList<CodexAgentTimelineEvent> Events, bool Truncated);

internal static class CodexAgentActivityAnalysis
{
    internal static CodexAgentActivityReport Analyze(CodexActivityRead data, CodexAnalyticsRange range,
        IReadOnlyDictionary<string, string> filters, SqliteConnection connection, SqliteTransaction transaction)
    {
        var index = data.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var evidence = CodexAgentActivityModel.Build(data, range, filters);
        var reconstructed = Segments(evidence.Reconstructed, [], index, direct: false);
        var observed = Segments(evidence.Observed, evidence.ObservedWindows, index, direct: true);
        var delegates = CodexAgentDelegations.Resolve(data, range, filters);
        var usage = CodexAgentDelegations.ReadUsage(connection, transaction,
            delegates.Where(row => row.Spawn).Select(row => row.ChildId), range);
        var responses = CountResponses(connection, transaction, data.Threads, range, filters);
        return new(range, data.Coverage, Totals(reconstructed, evidence.Reconstructed, responses, index),
            Totals(observed, evidence.Observed, null, index), Series(range, reconstructed, observed),
            Groups(evidence.Reconstructed, index), CodexAgentDelegations.Matrix(delegates, usage),
            Roots(data, evidence, delegates, range, filters), evidence.UnknownBoundaries,
            Slots(data, evidence.Reconstructed, index), evidence.ObservationGaps,
            delegates.Count(row => row.Spawn), delegates.Count(row => !row.Spawn));
    }

    private static long? CountResponses(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<CodexActivityThread> threads, CodexAnalyticsRange range, IReadOnlyDictionary<string, string> filters)
    {
        var rows = CodexAgentDelegations.ReadUsage(connection, transaction,
            threads.Where(thread => CodexAgentActivityModel.MatchesThread(thread, filters)).Select(thread => thread.Id), range, filters);
        return rows.Count == 0 ? null : rows.Values.Sum(row => row.Responses);
    }

    internal static (CodexAgentTimelineTrack[] Tracks, int Total) Timeline(CodexActivityRead data,
        CodexAnalyticsRange range, string root, int offset, int limit)
    {
        var index = data.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["root"] = root };
        var evidence = CodexAgentActivityModel.Build(data, range, filters);
        var intervals = evidence.Reconstructed.Concat(evidence.Observed).ToLookup(span => span.ThreadId);
        var events = data.Events.GroupBy(row => row.ThreadId).SelectMany(group =>
        {
            var owned = CodexAgentActivityModel.OwnedTurns(group.Select(row => row.Event));
            return group.Where(row => row.Event.At >= range.From && row.Event.At < range.To &&
                row.Event.Kind is not ("turnContext" or "agentIdentity") && CodexAgentActivityModel.Confirmed(row.Event, owned));
        }).ToLookup(row => row.ThreadId, row => row.Event);
        var active = data.Threads.Where(thread => thread.RootId == root &&
            (thread.Id == root || intervals.Contains(thread.Id) || events.Contains(thread.Id))).ToArray();
        var children = active.Where(thread => thread.Id != root && thread.ParentId is not null)
            .ToLookup(thread => thread.ParentId!, StringComparer.Ordinal);
        var order = new List<(CodexActivityThread Thread, int Depth)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (index.TryGetValue(root, out var leader)) AddTree(leader, 0);
        foreach (var orphan in active.OrderBy(thread => thread.CreatedAt).ThenBy(thread => thread.Id, StringComparer.Ordinal))
            AddTree(orphan, 0);

        return (order.Skip(offset).Take(limit).Select(row =>
        {
            const int perTrack = 200;
            var spans = intervals[row.Thread.Id].OrderBy(span => span.From).ThenBy(span => span.Kind, StringComparer.Ordinal)
                .Take(perTrack + 1).ToArray();
            var markers = events[row.Thread.Id].OrderBy(evt => evt.At).ThenBy(evt => evt.Kind, StringComparer.Ordinal)
                .Take(perTrack + 1).Select(evt => new CodexAgentTimelineEvent(evt.At, evt.Kind, evt.RelatedId)).ToArray();
            return new CodexAgentTimelineTrack(row.Thread, row.Depth, spans.Take(perTrack).ToArray(),
                markers.Take(perTrack).ToArray(), spans.Length > perTrack || markers.Length > perTrack);
        }).ToArray(), order.Count);

        void AddTree(CodexActivityThread thread, int depth)
        {
            if (!seen.Add(thread.Id)) return;
            order.Add((thread, depth));
            if (depth >= 32) return;
            foreach (var child in children[thread.Id].OrderBy(child => child.CreatedAt).ThenBy(child => child.Id, StringComparer.Ordinal))
                AddTree(child, depth + 1);
        }
    }

    private static CodexAgentActivityTotals Totals(Segment[] segments, CodexAgentInterval[] spans, long? responses,
        Dictionary<string, CodexActivityThread> catalog)
    {
        var accumulator = new Area();
        foreach (var segment in segments) accumulator.Add(segment, segment.From, segment.To);
        var totals = accumulator.Result();
        var byKind = spans.ToLookup(span => span.Kind);
        return new(totals.CoveredSeconds, totals.AverageParents, totals.AverageSubagents, totals.PeakParents, totals.PeakSubagents,
            Seconds(byKind["turn"], "turn", totals.CoveredSeconds > 0),
            Seconds(byKind["agentWait"], "agentWait"), Seconds(byKind["inputWait"], "inputWait"),
            Seconds(byKind["approvalWait"], "approvalWait"), Seconds(byKind["model"], "model"), responses,
            Seconds(byKind["agentWait"].Where(span => catalog[span.ThreadId].Relation == "root"), "agentWait"));
    }

    private static CodexAgentActivityGroup[] Groups(CodexAgentInterval[] spans, Dictionary<string, CodexActivityThread> catalog)
    {
        var rows = new List<CodexAgentActivityGroup>();
        foreach (var dimension in new[] { "project", "model", "role", "agent" })
        {
            rows.AddRange(spans.GroupBy(span => dimension switch
                {
                    "project" => catalog[span.ThreadId].Project ?? "unknown",
                    "model" => span.Model ?? "unknown",
                    "role" => catalog[span.ThreadId].Role ?? "unknown",
                    _ => span.ThreadId
                }).Select(group => new CodexAgentActivityGroup(dimension, group.Key, Seconds(group, "turn"),
                    Seconds(group, "agentWait"), Seconds(group, "inputWait"), Seconds(group, "approvalWait"),
                    Seconds(group, "model")))
                .OrderByDescending(group => group.TurnSeconds ?? 0).ThenBy(group => group.Key, StringComparer.Ordinal).Take(100));
        }
        return rows.ToArray();
    }

    private static CodexAgentActivityRoot[] Roots(CodexActivityRead data, CodexAgentEvidence evidence, CodexAgentDelegation[] delegates,
        CodexAnalyticsRange range, IReadOnlyDictionary<string, string> filters)
    {
        var catalog = data.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var spans = evidence.Reconstructed.Where(span => span.Kind == "turn").ToLookup(span => catalog[span.ThreadId].RootId);
        var rootCandidates = evidence.Reconstructed.Concat(evidence.Observed).Select(span => catalog[span.ThreadId].RootId)
            .Concat(delegates.Select(item => catalog[item.ParentId].RootId))
            .Concat(data.Events.Where(evt => evt.Event.At >= range.From && evt.Event.At < range.To &&
                catalog.TryGetValue(evt.ThreadId, out var owner) && CodexAgentActivityModel.MatchesThread(owner, filters))
                .Select(evt => catalog[evt.ThreadId].RootId))
            .Distinct(StringComparer.Ordinal).Select(id => catalog.GetValueOrDefault(id)).OfType<CodexActivityThread>();
        return rootCandidates.OrderByDescending(root => root.CreatedAt).ThenBy(root => root.Id, StringComparer.Ordinal)
            .Take(250).Select(root =>
            {
                var parent = spans[root.Id].Where(span => span.ThreadId == root.Id).ToArray();
                var children = spans[root.Id].Where(span => catalog[span.ThreadId].Relation == "subagent").ToArray();
                var subagent = Seconds(children, "turn");
                double? elapsed = parent.Length == 0 ? null : (parent.Max(span => span.To) - parent.Min(span => span.From)).TotalSeconds;
                return new CodexAgentActivityRoot(root.Id, root.Project, root.CreatedAt, Seconds(parent, "turn"), subagent, elapsed,
                    elapsed is > 0 && subagent.HasValue ? Round(subagent.Value / elapsed.Value) : null);
            }).ToArray();
    }

    private static CodexAgentActivitySlots Slots(CodexActivityRead data, CodexAgentInterval[] spans,
        Dictionary<string, CodexActivityThread> catalog)
    {
        var limits = data.Events.Where(row => row.Event.Kind == "slotLimit" && row.Event.Evidence == "configuredEffective" &&
            row.Event.Value is > 0 && row.Event.TurnId is not null && catalog[row.ThreadId].Relation == "root")
            .ToLookup(row => (row.ThreadId, row.Event.TurnId), row => row.Event);
        var children = spans.Where(span => span.Kind == "turn" && catalog[span.ThreadId].Relation == "subagent")
            .ToLookup(span => catalog[span.ThreadId].RootId);
        double total = 0, used = 0, covered = 0;
        var seen = new HashSet<(string, string?)>();
        foreach (var turn in spans.Where(span => span.Kind == "turn" && span.TurnId is not null))
        {
            var key = (turn.ThreadId, turn.TurnId);
            if (!seen.Add(key)) continue;
            var settings = limits[key].Where(evt => evt.At < turn.To).OrderBy(evt => evt.At).ToArray();
            for (var index = 0; index < settings.Length; index++)
            {
                var from = settings[index].At > turn.From ? settings[index].At : turn.From;
                var to = index + 1 < settings.Length && settings[index + 1].At < turn.To ? settings[index + 1].At : turn.To;
                if (to <= from) continue;
                var seconds = (to - from).TotalSeconds;
                covered += seconds;
                total += seconds * settings[index].Value!.Value;
                used += CodexAgentActivityModel.Seconds(children[turn.ThreadId].Where(span => span.From < to && span.To > from)
                    .Select(span => span with { From = span.From < from ? from : span.From, To = span.To > to ? to : span.To }), "turn");
            }
        }
        return total > 0 ? new(Round(covered), Round(used), Round(total), Round(used / total)) : new(0, null, null, null);
    }

    private static double? Seconds(IEnumerable<CodexAgentInterval> spans, string kind, bool knownZero = false)
    {
        var seconds = CodexAgentActivityModel.Seconds(spans, kind);
        return seconds > 0 || knownZero ? Round(seconds) : null;
    }

    private static Segment[] Segments(CodexAgentInterval[] spans, CodexAgentWindow[] windows,
        Dictionary<string, CodexActivityThread> catalog, bool direct)
    {
        var boundaries = new SortedDictionary<DateTimeOffset, (int Parents, int Subs, int Covered)>();
        foreach (var thread in spans.Where(span => span.Kind == "turn").GroupBy(span => span.ThreadId))
        {
            var relation = catalog[thread.Key].Relation;
            if (relation is not ("root" or "subagent")) continue;
            foreach (var span in CodexAgentActivityModel.Union(thread.Select(span => new CodexAgentWindow(span.From, span.To))))
            {
                var parent = relation == "root" ? 1 : 0;
                Update(span.From, parent, 1 - parent, 0);
                Update(span.To, -parent, parent - 1, 0);
            }
        }
        foreach (var window in CodexAgentActivityModel.Union(windows))
        {
            Update(window.From, 0, 0, 1);
            Update(window.To, 0, 0, -1);
        }

        var segments = new List<Segment>();
        DateTimeOffset? previous = null;
        int parents = 0, subagents = 0, covered = 0;
        foreach (var (time, delta) in boundaries)
        {
            if (previous is { } begin && time > begin && (direct ? covered > 0 : parents > 0 || subagents > 0))
                segments.Add(new(begin, time, parents, subagents));
            parents += delta.Parents;
            subagents += delta.Subs;
            covered += delta.Covered;
            previous = time;
        }
        return segments.ToArray();

        void Update(DateTimeOffset at, int p, int s, int c)
        {
            var old = boundaries.GetValueOrDefault(at);
            boundaries[at] = (old.Parents + p, old.Subs + s, old.Covered + c);
        }
    }

    private static CodexAgentActivityBucket[] Series(CodexAnalyticsRange range, Segment[] reconstructed, Segment[] observed)
    {
        var span = range.To - range.From;
        var desired = span.TotalMinutes / 160;
        var minutes = new[] { 1, 5, 15, 60, 360, 1440, 4320, 10080 }.First(size => size >= desired);
        var step = TimeSpan.FromMinutes(minutes);
        var count = (int)Math.Ceiling(span.Ticks / (double)step.Ticks);
        var reconstructedBuckets = Fold(reconstructed);
        var observedBuckets = Fold(observed);
        return Enumerable.Range(0, count).Select(index =>
        {
            var from = range.From.AddTicks(step.Ticks * index);
            var to = index == count - 1 ? range.To : range.From.AddTicks(step.Ticks * (index + 1));
            return new CodexAgentActivityBucket(from, to, reconstructedBuckets[index].Result(), observedBuckets[index].Result());
        }).ToArray();

        Area[] Fold(IEnumerable<Segment> values)
        {
            var areas = new Area[count];
            foreach (var value in values)
            {
                var from = value.From;
                while (from < value.To)
                {
                    var index = (int)((from - range.From).Ticks / step.Ticks);
                    var boundary = index == count - 1 ? range.To : range.From.AddTicks(step.Ticks * (index + 1));
                    var to = value.To < boundary ? value.To : boundary;
                    areas[index].Add(value, from, to);
                    from = to;
                }
            }
            return areas;
        }
    }

    private static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
    private sealed record Segment(DateTimeOffset From, DateTimeOffset To, int Parents, int Subs);
    private struct Area
    {
        private double covered, parents, subagents;
        private int parentPeak, subagentPeak;

        internal void Add(Segment segment, DateTimeOffset from, DateTimeOffset to)
        {
            var seconds = (to - from).TotalSeconds;
            covered += seconds;
            parents += seconds * segment.Parents;
            subagents += seconds * segment.Subs;
            parentPeak = Math.Max(parentPeak, segment.Parents);
            subagentPeak = Math.Max(subagentPeak, segment.Subs);
        }

        internal readonly CodexAgentConcurrency Result() => covered > 0
            ? new(Round(covered), Round(parents / covered), Round(subagents / covered), parentPeak, subagentPeak)
            : new(0, null, null, null, null);
    }
}
