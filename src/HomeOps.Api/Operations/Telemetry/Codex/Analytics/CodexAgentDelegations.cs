using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexAgentDelegationCategory(string? Project, string? ParentModel, string? ParentEffort,
    string? ChildModel, string? ChildEffort, string? RequestedModel, string? RequestedEffort, string? Role,
    int Spawns, int Followups, int Children, CodexAnalyticsTotals? Totals);
internal sealed record CodexAgentDelegation(string ParentId, string ChildId, DateTimeOffset At, bool Spawn, string? Project,
    string? ParentModel, string? ParentEffort, string? ChildModel, string? ChildEffort, string? RequestedModel,
    string? RequestedEffort, string? Role);

internal static class CodexAgentDelegations
{
    internal static CodexAgentDelegation[] Resolve(CodexActivityRead data, CodexAnalyticsRange range,
        IReadOnlyDictionary<string, string> filters)
    {
        var catalog = data.Threads.ToDictionary(thread => thread.Id, StringComparer.Ordinal);
        var validated = data.Events.GroupBy(row => row.ThreadId).SelectMany(group =>
        {
            var owned = CodexAgentActivityModel.OwnedTurns(group.Select(row => row.Event));
            return group.Where(row => CodexAgentActivityModel.Confirmed(row.Event, owned));
        }).ToArray();
        var contexts = validated.Where(row => row.Event.Kind == "turnContext")
            .ToLookup(row => row.ThreadId, row => row.Event, StringComparer.Ordinal);
        var replies = validated.Where(row => row.Event.Kind == "modelResponse")
            .ToLookup(row => row.ThreadId, row => row.Event, StringComparer.Ordinal);
        var resolved = new List<CodexAgentDelegation>();
        var spawned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in validated.GroupBy(row => row.ThreadId))
        {
            if (!catalog.TryGetValue(group.Key, out var parent) || !CodexAgentActivityModel.MatchesThread(parent, filters))
                continue;
            var events = group.Select(row => row.Event).OrderBy(row => row.At).ToArray();
            var identities = events.Where(evt => evt.Kind == "agentIdentity" && evt.RelatedId is not null).ToArray();
            var results = events.Where(evt => evt.Kind is "spawnResult" or "followupResult").ToLookup(evt => evt.Key);
            var requests = events.Where(evt => evt.Kind is "spawnRequest" or "followupRequest")
                .Where(evt => evt.At >= range.From && evt.At < range.To).DistinctBy(evt => (evt.Kind, evt.Key)).ToArray();
            foreach (var request in requests)
            {
                var spawn = request.Kind == "spawnRequest";
                var result = results[request.Key].Where(evt => evt.At >= request.At &&
                    evt.Kind == (spawn ? "spawnResult" : "followupResult"))
                    .OrderByDescending(evt => evt.RelatedId is not null).ThenByDescending(evt => evt.Model is not null)
                    .ThenBy(evt => evt.At).FirstOrDefault();
                if (result is null) continue;
                var verified = Child(request, result, identities, catalog, group.Key, spawn);
                if (verified is null) continue;

                var parentContext = ContextAt(contexts[parent.Id], request.TurnId, request.At);
                var parentModel = request.Model ?? parentContext?.Model;
                var parentEffort = request.Effort ?? parentContext?.Effort;
                if (!CodexAgentActivityModel.MatchesSettings(parentModel, parentEffort, filters)) continue;
                if (spawn && !spawned.Add(verified.Id)) continue;

                var cutoff = requests.Where(other => other.At > request.At &&
                    (other.RelatedId == verified.Id || SameTarget(other.Target, request.Target ?? result.Target)))
                    .MinBy(other => other.At)?.At ?? DateTimeOffset.MaxValue;
                var after = spawn ? verified.CreatedAt ?? request.At : request.At;
                var actual = replies[verified.Id].Where(context => context.At >= after && context.At < cutoff &&
                    (context.Model is not null || context.Effort is not null)).MinBy(context => context.At);
                var childContext = contexts[verified.Id].Where(context => context.At >= after && context.At < cutoff &&
                    (context.Model is not null || context.Effort is not null)).MinBy(context => context.At);
                resolved.Add(new(parent.Id, verified.Id, request.At, spawn, parent.Project,
                    parentModel, parentEffort, actual?.Model ?? childContext?.Model,
                    actual?.Effort ?? childContext?.Effort,
                    request.RequestedModel ?? result.RequestedModel, request.RequestedEffort ?? result.RequestedEffort,
                    request.Role ?? verified.Role));
            }
        }
        return resolved.OrderBy(row => row.At).ThenBy(row => row.ChildId, StringComparer.Ordinal).ToArray();
    }

    private static CodexActivityLogEvent? ContextAt(IEnumerable<CodexActivityLogEvent> source, string? turnId,
        DateTimeOffset timestamp) => turnId is null ? null :
        source.Where(evt => evt.TurnId == turnId && evt.At <= timestamp).MaxBy(evt => evt.At);

    private static CodexActivityThread? Child(CodexActivityLogEvent request, CodexActivityLogEvent result,
        CodexActivityLogEvent[] identities, Dictionary<string, CodexActivityThread> catalog, string parent, bool spawn)
    {
        var related = result.RelatedId ?? request.RelatedId;
        if (related is not null && catalog.TryGetValue(related, out var direct) && IsCandidate(direct)) return direct;

        var target = result.Target ?? request.Target;
        if (target is null) return null;
        var candidates = identities.Where(evt => SameTarget(evt.Target, target))
            .Select(evt => catalog.GetValueOrDefault(evt.RelatedId!)).OfType<CodexActivityThread>()
            .Where(IsCandidate).DistinctBy(thread => thread.Id).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;

        bool IsCandidate(CodexActivityThread thread)
        {
            if (thread.ParentId != parent || thread.Relation != "subagent") return false;
            return thread.CreatedAt is not { } created ? related == thread.Id :
                spawn ? created >= request.At.AddSeconds(-5) && created <= result.At.AddSeconds(15) :
                created <= result.At;
        }
    }

    private static bool SameTarget(string? a, string? b) =>
        a is not null && b is not null &&
        (a == b || a[(a.LastIndexOf('/') + 1)..] == b[(b.LastIndexOf('/') + 1)..]);

    internal static CodexAgentDelegationCategory[] Matrix(CodexAgentDelegation[] delegations,
        IReadOnlyDictionary<string, CodexAnalyticsTotals> usage)
    {
        return delegations.GroupBy(row => (row.Project, row.ParentModel, row.ParentEffort, row.ChildModel, row.ChildEffort,
            row.RequestedModel, row.RequestedEffort, row.Role)).Select(group =>
        {
            var key = group.Key;
            var spawned = group.Where(row => row.Spawn).Select(row => row.ChildId).Distinct(StringComparer.Ordinal).ToArray();
            var costs = spawned.Where(usage.ContainsKey).Select(id => usage[id]).ToArray();
            CodexAnalyticsTotals? totals = costs.Length == 0 ? null : new(costs.Sum(value => value.Input),
                costs.Sum(value => value.CachedInput), costs.Sum(value => value.Output), costs.Sum(value => value.Reasoning),
                costs.Sum(value => value.Responses), costs.Any(value => value.EstimatedCredits is not null)
                    ? costs.Sum(value => value.EstimatedCredits ?? 0) : null,
                costs.Sum(value => value.RatedResponses), costs.Sum(value => value.AssumedSpeedResponses));
            return new CodexAgentDelegationCategory(key.Project, key.ParentModel, key.ParentEffort, key.ChildModel,
                key.ChildEffort, key.RequestedModel, key.RequestedEffort, key.Role, spawned.Length,
                group.Count(row => !row.Spawn), group.Select(row => row.ChildId).Distinct(StringComparer.Ordinal).Count(), totals);
        }).OrderByDescending(row => row.Spawns + row.Followups).ThenBy(row => row.Project, StringComparer.Ordinal)
            .ThenBy(row => row.ParentModel, StringComparer.Ordinal).ThenBy(row => row.ChildModel, StringComparer.Ordinal)
            .ThenBy(row => row.ParentEffort, StringComparer.Ordinal).ThenBy(row => row.ChildEffort, StringComparer.Ordinal)
            .ThenBy(row => row.Role, StringComparer.Ordinal).ThenBy(row => row.RequestedModel, StringComparer.Ordinal)
            .ThenBy(row => row.RequestedEffort, StringComparer.Ordinal).Take(160).ToArray();
    }

    internal static Dictionary<string, CodexAnalyticsTotals> ReadUsage(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<string> ids, CodexAnalyticsRange range, IReadOnlyDictionary<string, string>? settings = null)
    {
        var keys = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0) return new(StringComparer.Ordinal);
        CodexCreditRateCard.Register(connection);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(keys));
        command.Parameters.AddWithValue("$from", range.From.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$to", range.To.ToUnixTimeMilliseconds());
        var filter = "";
        foreach (var column in new[] { "model", "effort" })
        {
            if (settings is null || !settings.TryGetValue(column, out var value)) continue;
            command.Parameters.AddWithValue("$" + column, value);
            filter += $" AND COALESCE(r.{column}, 'unknown') = ${column}";
        }
        command.CommandText = $"""
            WITH costs AS MATERIALIZED (
              SELECT t.public_id,r.input,r.cached_input,r.output,r.reasoning,r.speed,
                {CodexCreditRateCard.SqlFunction}(r.model,r.speed,r.at_ms,r.day,r.input,r.cached_input,r.output) AS credit
              FROM json_each($ids) chosen
              CROSS JOIN threads t ON t.public_id = chosen.value
              CROSS JOIN responses r ON t.id = r.thread_id COLLATE NOCASE
              WHERE r.at_ms >= $from AND r.at_ms < $to{filter}
            )
            SELECT public_id, sum(input),sum(cached_input),sum(output),sum(reasoning),count(*),
                sum(credit), count(credit),sum(CASE WHEN credit IS NOT NULL AND speed IS NULL THEN 1 ELSE 0 END)
            FROM costs GROUP BY public_id
            """;
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, CodexAnalyticsTotals>(StringComparer.Ordinal);
        while (reader.Read()) result.Add(reader.GetString(0), new(reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.IsDBNull(6) ? null : Convert.ToDecimal(reader.GetDouble(6)), reader.GetInt64(7), reader.GetInt64(8)));
        return result;
    }
}
