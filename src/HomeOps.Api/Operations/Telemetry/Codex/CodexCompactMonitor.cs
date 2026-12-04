namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexCompactSnapshot(DateTimeOffset GeneratedAt, CodexSourceHealth[] Sources,
    CodexCompactSession[] Sessions);
internal sealed record CodexCompactSession(string Id, string? Project, string? Title, bool Active,
    CodexCompactRow Row, CodexCompactRow[] Agents);
internal sealed record CodexCompactRow(string Id, string Status, CodexModel? Model, DateTimeOffset? TimeAt,
    string? AgentName = null, string? AgentPath = null, string? Role = null);

internal static class CodexCompactMonitor
{
    internal static readonly TimeSpan InactivityLifetime = TimeSpan.FromMinutes(5);

    internal static CodexCompactSession[] Build(IReadOnlyDictionary<string, CodexLiveThread> views,
        IReadOnlyDictionary<string, List<CodexLiveThread>> members,
        IReadOnlyDictionary<string, DateTimeOffset?> work, DateTimeOffset now)
    {
        var sessions = new List<(CodexLiveThread Root, CodexCompactSession Session)>();
        foreach (var (id, tree) in members)
        {
            var root = views[id];
            var agents = tree.Where(row => row.Id != id && row.Relation == "subagent").ToArray();
            var active = tree.Any(Working);
            var latestWork = tree.Select(ActivityAt).Max();
            if (!active && (latestWork is null || now - latestWork >= InactivityLifetime)) continue;

            var turn = root.LatestTurn?.Value;
            var boundary = turn?.StartedAt;
            if (boundary is null && turn?.EndedAt is { } end && turn.DurationMs is { } duration && duration >= 0 &&
                duration <= (end - DateTimeOffset.MinValue).TotalMilliseconds)
                boundary = end.AddMilliseconds(-duration);
            // Without a trustworthy run boundary, only runtime-confirmed agents can be assigned.
            var membership = new Dictionary<string, bool>(StringComparer.Ordinal);
            var visibleAgents = agents.Where(row => Working(row) || BelongsToRun(row, 0))
                .OrderByDescending(Working).ThenBy(row => row.CreatedAt ?? DateTimeOffset.MaxValue)
                .ThenBy(row => row.Id, StringComparer.Ordinal).Select(row => Row(row, ActivityAt(row))).ToArray();
            sessions.Add((root, new(id, root.Project, root.Title?.Value, active,
                Row(root, latestWork, true), visibleAgents)));

            bool BelongsToRun(CodexLiveThread row, int depth)
            {
                if (row.Id == id) return true;
                if (membership.TryGetValue(row.Id, out var included)) return included;
                if (depth >= 64 || boundary is not { } start) return false;
                var participated = row.CreatedAt >= start || row.LatestTurn?.Value.StartedAt >= start ||
                    row.Tasks.Any(task => task.At >= start);
                included = participated && row.ParentId is { } parent && views.TryGetValue(parent, out var owner) &&
                    BelongsToRun(owner, depth + 1);
                membership[row.Id] = included;
                return included;
            }
        }
        return sessions.OrderByDescending(item => item.Session.Active)
            .ThenBy(item => item.Root.CreatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(item => item.Root.Id, StringComparer.Ordinal).Select(item => item.Session).ToArray();

        DateTimeOffset? ActivityAt(CodexLiveThread row)
        {
            var turn = row.LatestTurn?.Value;
            return new[] { work.GetValueOrDefault(row.Id), turn?.StartedAt, turn?.EndedAt }.Max();
        }
    }

    private static CodexCompactRow Row(CodexLiveThread row, DateTimeOffset? activity, bool root = false)
    {
        var status = Status(row);
        var turn = row.LatestTurn?.Value;
        DateTimeOffset? timeAt;
        if (Working(row))
            timeAt = turn?.Outcome == "inProgress" ? turn.StartedAt ?? activity : null;
        else
            timeAt = root ? activity : turn?.EndedAt ?? activity;
        return new(row.Id, status, row.Model?.Value, timeAt, row.AgentName, row.AgentPath, row.Role);
    }

    private static bool Working(CodexLiveThread row) => row.Activity.Value == "running" ||
        CodexMonitorProjection.IsWaiting(row.Activity.Value);

    private static string Status(CodexLiveThread row)
    {
        if (Working(row)) return row.Activity.Value;
        if (row.ThreadStatus.Value == "systemError") return "systemError";
        if (row.LatestTurn?.Value.Outcome is "completed" or "failed" or "interrupted") return row.LatestTurn.Value.Outcome;
        return row.ThreadStatus.Value == "idle" ? "idle" : "unknown";
    }
}
