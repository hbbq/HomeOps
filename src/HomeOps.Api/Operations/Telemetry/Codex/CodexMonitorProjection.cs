using System.Security.Cryptography;
using System.Text;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal static class CodexMonitorProjection
{
    internal static CodexLiveThread[] Build(IReadOnlyCollection<CodexThreadRecord> rows, CodexDaemonBatch daemon,
        DateTimeOffset? daemonAt, bool runtimeFresh, CodexRolloutBatch rollouts,
        DateTimeOffset? sqliteAt, bool sqliteFresh, bool rolloutFresh, bool includeTaskText,
        CodexMonitorProjects? projects, CodexMonitorLimits? limits, DateTimeOffset now, int recentHours,
        IReadOnlyDictionary<string, CodexValue<string>>? titles = null, bool completeMetadata = true,
        List<CodexCompactSession>? compactSessions = null)
    {
        var indexed = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        // When metadata is delayed, preserve visible daemon threads with unclassified identity.
        if (runtimeFresh)
        {
            foreach (var (id, runtime) in daemon.Threads)
                if (runtime.Status is "active" or "idle" or "systemError")
                    indexed.TryAdd(id, new(id, null, "unknown", null, null, null, null, null, null, null, null, null, null, null, null));
        }

        var aliases = indexed.Keys.ToDictionary(id => id, PublicId, StringComparer.Ordinal);
        var taskGroups = rollouts.Threads.Values.SelectMany(facts => facts.Tasks.Select(task => (Task: task, facts.ObservedAt)))
            .ToLookup(item => item.Task.ParentId);
        var views = indexed.Values.Select(Project).ToDictionary(row => row.Id, StringComparer.Ordinal);
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var members = new Dictionary<string, List<CodexLiveThread>>(StringComparer.Ordinal);
        foreach (var view in views.Values)
        {
            var root = Root(view);
            if (!members.TryGetValue(root.Id, out var group))
                members[root.Id] = group = [];
            group.Add(view);
            if (view.ThreadStatus.Value == "active" ||
                view.ParentId is null && view.LatestTurn?.Value.EndedAt >= now.AddHours(-recentHours))
                roots.Add(root.Id);
        }

        if (compactSessions is not null)
        {
            var work = indexed.Values.ToDictionary(row => aliases[row.Id], row =>
                rollouts.Threads.GetValueOrDefault(row.Id)?.WorkActivityAt, StringComparer.Ordinal);
            compactSessions.AddRange(CodexCompactMonitor.Build(views, members, work, now));
        }

        var spawned = views.Values.Where(row => row.Relation == "subagent").ToLookup(row => row.ParentId);
        var result = new List<CodexLiveThread>();
        var orderedRoots = roots.Select(id => (Id: id, Active: members[id].Any(row => row.ThreadStatus.Value == "active")))
            .OrderByDescending(root => root.Active)
            .ThenBy(root => root.Active ? views[root.Id].CreatedAt ?? DateTimeOffset.MaxValue : DateTimeOffset.MaxValue)
            .ThenByDescending(root => root.Active ? null : views[root.Id].LatestTurn?.Value.EndedAt)
            .ThenBy(root => root.Id, StringComparer.Ordinal);
        foreach (var (rootId, _) in orderedRoots)
        {
            var root = views[rootId];
            var agents = members[rootId].Where(row => row.ParentId is not null && row.Relation == "subagent").ToArray();
            var tree = new List<CodexLiveThread> { root };
            for (var index = 0; index < tree.Count; index++)
                tree.AddRange(spawned[tree[index].Id]);
            result.Add(root with { Concurrency = new(
                agents.Count(row => row.Activity.Value == "running"),
                agents.Count(row => IsWaiting(row.Activity.Value)),
                agents.Count(row => row.Activity.Value == "unknown" &&
                    row.Lifecycle.Value != "closed" && !Terminal(row.LatestTurn?.Value.Outcome)),
                limits?.Read(root.Cwd)), TreeTokens = SumTree(tree, sqliteFresh && completeMetadata) });
            result.AddRange(members[rootId].Where(row => row.Id != rootId)
                .OrderBy(row => row.CreatedAt ?? DateTimeOffset.MaxValue).ThenBy(row => row.Id, StringComparer.Ordinal));
        }
        return result.ToArray();

        CodexLiveThread Root(CodexLiveThread view)
        {
            var current = view;
            var hops = 0;
            while (current.ParentId is { } parent && views.TryGetValue(parent, out var owner) && hops++ < 64)
                current = owner;
            return current.ParentId is null ? current : view;
        }

        CodexLiveThread Project(CodexThreadRecord row)
        {
            rollouts.Threads.TryGetValue(row.Id, out var facts);
            var fileObservedAt = facts?.ObservedAt;
            var fileFresh = rolloutFresh && fileObservedAt is { } observed && now - observed < TimeSpan.FromSeconds(15);
            daemon.Threads.TryGetValue(row.Id, out var runtime);
            var threadStatus = runtimeFresh ? runtime?.Status ?? "unknown" : "unknown";
            var status = Value(threadStatus, runtime is null ? "none" : "appServer", daemonAt, null,
                runtimeFresh && runtime is not null);
            var useRolloutTurn = NewerTurn(facts?.Turn, row.Turn);
            var turn = useRolloutTurn ? facts?.Turn : row.Turn;
            var latest = turn is null ? null : Value(turn, useRolloutTurn ? "jsonl" : "sqlite",
                useRolloutTurn ? fileObservedAt : sqliteAt, turn.EndedAt ?? turn.StartedAt,
                useRolloutTurn ? fileFresh : sqliteFresh);
            var activity = Activity(threadStatus, runtime?.Flags ?? [], fileFresh ? facts : null, turn);
            var activityValue = Value(activity, activity == "waitingOnAgent" ? "jsonl" : status.Evidence.Source,
                activity == "waitingOnAgent" ? fileObservedAt : daemonAt,
                activity == "waitingOnAgent" ? facts?.ActivityAt : null, runtimeFresh && activity != "unknown");
            var life = facts?.Lifecycle ?? (row.CreatedAt.HasValue ? "observed" : "unknown");
            if (threadStatus == "active" && life == "closed") life = "observed";
            var lifecycle = Value(life, facts?.Lifecycle is null ? "sqlite" : "jsonl", facts?.Lifecycle is null ? sqliteAt : fileObservedAt,
                facts?.LifecycleAt ?? row.CreatedAt, facts?.Lifecycle is null ? sqliteFresh : fileFresh);
            var activityAt = facts?.LastActivityAt;
            var useLogTime = activityAt.HasValue && (!row.UpdatedAt.HasValue || activityAt.Value >= row.UpdatedAt.Value);
            var last = useLogTime ? activityAt : row.UpdatedAt;
            var lastActivity = last.HasValue
                ? Value(last.Value, useLogTime ? "jsonl" : "sqlite", useLogTime ? fileObservedAt : sqliteAt, last,
                    useLogTime ? fileFresh : sqliteFresh) : null;
            var hasModel = facts?.Model is not null || facts?.Effort is not null;
            var model = hasModel ? Value(new CodexModel(Label(facts!.Model), Label(facts.Effort)),
                    "jsonl", fileObservedAt, facts.ModelAt, fileFresh) :
                row.Model is not null || row.Effort is not null ? Value(new CodexModel(Label(row.Model), Label(row.Effort)),
                    "sqlite", sqliteAt, row.UpdatedAt, sqliteFresh) : null;
            var usage = facts?.Usage;
            var tokens = usage is not null
                ? Value(new CodexTokens(usage.Responses, usage.Input, usage.CachedInput, usage.Output, usage.Reasoning,
                        usage.Input + usage.Output, usage.Coverage), "jsonl", fileObservedAt, usage.EventAt, fileFresh)
                : row.IndexedTokens is { } total ? Value(new CodexTokens(null, null, null, null, null, total, "indexed"),
                    "sqlite", sqliteAt, row.UpdatedAt, sqliteFresh) : null;
            var tasks = row.ParentId is null ? [] : taskGroups[row.ParentId]
                .Where(item => item.Task.ChildId == row.Id ||
                    item.Task.ChildId is null && row.AgentPath is not null && row.AgentPath == item.Task.AgentPath)
                .DistinctBy(item => (item.Task.Kind, item.Task.At)).OrderByDescending(item => item.Task.At).Take(12)
                .Select(item => new CodexTask(item.Task.Kind,
                    includeTaskText && now - item.Task.At < TimeSpan.FromHours(24) ? item.Task.Text : null, item.Task.At,
                    Evidence("jsonl", item.ObservedAt, item.Task.At,
                        rolloutFresh && item.ObservedAt is { } observedAt && now - observedAt < TimeSpan.FromSeconds(15)))).ToArray();
            var liveCwd = runtimeFresh ? CodexMonitorProjects.WorkingDirectory(runtime?.Cwd) : null;
            var cwd = liveCwd ?? CodexMonitorProjects.WorkingDirectory(row.Cwd);
            var project = projects?.Resolve(cwd, row.Project) ??
                CodexMonitorProjects.SafeText(row.Project, 128) ?? (cwd is null ? null : CodexMonitorProjects.DirectoryLabel(cwd));
            var title = ReadTitle(row, runtime, daemonAt, runtimeFresh, sqliteAt, sqliteFresh, titles);
            var cwdEvidence = cwd is null ? null : liveCwd is not null
                ? Evidence("appServer", daemonAt, null, runtimeFresh)
                : Evidence("sqlite", sqliteAt, null, sqliteFresh);
            var parentId = row.ParentId is { } parent && !MakesCycle(row.Id, parent) && aliases.TryGetValue(parent, out var alias) ? alias : null;
            return new(aliases[row.Id], parentId, row.Relation, project, AgentPath(row.AgentPath), Label(row.Nickname),
                Label(row.Role), row.CreatedAt, lastActivity, status, activityValue, lifecycle, latest, model, tokens, null,
                Evidence(row.CreatedAt.HasValue ? "sqlite" : "appServer", row.CreatedAt.HasValue ? sqliteAt : daemonAt,
                    row.CreatedAt, row.CreatedAt.HasValue ? sqliteFresh : runtimeFresh), tasks, cwd, title, CwdEvidence: cwdEvidence);
        }

        bool MakesCycle(string child, string parent)
        {
            for (var depth = 0; depth < 64; depth++)
            {
                if (child == parent) return true;
                if (!indexed.TryGetValue(parent, out var owner) || owner.ParentId is null) return false;
                parent = owner.ParentId;
            }
            return true;
        }
    }

    private static CodexValue<string>? ReadTitle(CodexThreadRecord row, CodexRuntime? runtime,
        DateTimeOffset? daemonAt, bool runtimeFresh, DateTimeOffset? sqliteAt, bool sqliteFresh,
        IReadOnlyDictionary<string, CodexValue<string>>? titles)
    {
        if (runtimeFresh && CodexMonitorProjects.SafeText(runtime?.Name, 2048) is { } live)
            return Value(live, "appServer", daemonAt, null, true);
        if (sqliteFresh && CodexMonitorProjects.SafeText(row.Name, 2048) is { } name)
            return Value(name, "sqlite", sqliteAt, null, true);
        if (titles?.GetValueOrDefault(row.Id) is { } indexed &&
            CodexMonitorProjects.SafeText(indexed.Value, 2048) is { } explicitTitle)
            return indexed with { Value = explicitTitle };
        if (CodexMonitorProjects.SafeText(row.Name, 2048) is { } storedName)
            return Value(storedName, "sqlite", sqliteAt, null, false);
        if (row.ParentId is null && row.Relation is "root" or "fork" &&
            CodexMonitorProjects.SafeText(row.Title, 160) is { } preview)
            return Value(preview, "sqlitePreview", sqliteAt, null, sqliteFresh);
        return null;
    }

    private static CodexValue<CodexTokens>? SumTree(List<CodexLiveThread> tree, bool metadataComplete)
    {
        // Each included response was already deduplicated and attributed to its own thread
        // by the rollout reader. Follow spawn edges only so a fork does not extend this total.
        var verified = tree.Select(row => row.Tokens).OfType<CodexValue<CodexTokens>>()
            .Where(item => item.Evidence.Source == "jsonl" && item.Value.Total.HasValue).ToArray();
        if (verified.Length == 0) return null;
        var fresh = verified.All(item => item.Evidence.Freshness == "fresh");
        var complete = metadataComplete && fresh && verified.Length == tree.Count &&
            verified.All(item => item.Value.Coverage == "complete");
        var tokens = new CodexTokens(verified.Sum(item => item.Value.Responses),
            verified.Sum(item => item.Value.Input), verified.Sum(item => item.Value.CachedInput),
            verified.Sum(item => item.Value.Output), verified.Sum(item => item.Value.Reasoning),
            verified.Sum(item => item.Value.Total), complete ? "complete" : "partial");
        return Value(tokens, "jsonl", verified.Min(item => item.Evidence.ObservedAt),
            verified.Max(item => item.Evidence.EventAt), fresh);
    }

    private static bool NewerTurn(CodexTurn? log, CodexTurn? stored)
    {
        if (log is null) return false;
        if (stored is null) return true;
        if (stored.Id is not null && log.Id == stored.Id)
            return Terminal(log.Outcome) || !Terminal(stored.Outcome);
        return (log.StartedAt ?? log.EndedAt) > (stored.StartedAt ?? stored.EndedAt);
    }

    private static string Activity(string status, string[] flags, CodexRolloutFacts? facts, CodexTurn? turn)
    {
        if (status is "idle" or "systemError") return "none";
        if (status != "active") return "unknown";
        if (flags.Contains("waitingOnApproval", StringComparer.Ordinal)) return "waitingOnApproval";
        if (flags.Contains("waitingOnUserInput", StringComparer.Ordinal)) return "waitingOnUserInput";
        if (facts?.Activity == "waitingOnAgent" && facts.Turn?.Id is { } turnId && turn?.Id == turnId &&
            turn.Outcome == "inProgress") return "waitingOnAgent";
        return "running";
    }

    internal static bool IsWaiting(string value) => value is "waitingOnAgent" or "waitingOnApproval" or "waitingOnUserInput";

    private static bool Terminal(string? outcome) => outcome is "completed" or "failed" or "interrupted";

    private static CodexValue<T> Value<T>(T value, string source, DateTimeOffset? observed, DateTimeOffset? at, bool fresh) =>
        new(value, Evidence(source, observed, at, fresh));

    private static CodexEvidence Evidence(string source, DateTimeOffset? observed, DateTimeOffset? at, bool fresh) =>
        new(source, observed, at, source == "none" || !observed.HasValue ? "unknown" : fresh ? "fresh" : "stale");

    private static string? Label(string? value) => value is { Length: > 0 and <= 100 } &&
        value.All(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_' or '.') ? value : null;

    private static string? AgentPath(string? value) => value is { Length: > 0 and <= 4096 } &&
        (value == "/root" || value.StartsWith("/root/", StringComparison.Ordinal)) &&
        !value.Any(char.IsControl) ? value : null;

    internal static string PublicId(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..24].ToLowerInvariant();
}
