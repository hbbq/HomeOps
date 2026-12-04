using System.Globalization;
using System.Text;
using System.Text.Json;
using static HomeOps.Api.Operations.Telemetry.Codex.CodexRolloutReader;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexActivityLogEvent(string Kind, DateTimeOffset At, string Key, string? TurnId = null,
    string? RelatedId = null, string? Model = null, string? Effort = null, string? RequestedModel = null,
    string? RequestedEffort = null, string? Role = null, int? Value = null, string? Evidence = null, string? Target = null,
    bool NeedsOwnedTurn = false);

internal sealed record CodexActivityPendingCall(string Key, string Kind, string? TurnId, string? RelatedId,
    string? Target, bool NeedsOwnedTurn);
internal sealed record CodexActivityLogCursor(string? TurnId = null, CodexActivityPendingCall[]? Calls = null,
    bool ParseGap = false, string? ContextTurn = null, string? Model = null, string? Effort = null,
    string? LastVerifiedTurn = null);

internal sealed class CodexActivityLogReader(CodexActivityLogCursor? cursor)
{
    internal const int PrefixLength = 512;
    private const int MaxPending = 128;
    private const int MaximumArguments = 32 * 1024;
    private const int MaximumOutput = 16 * 1024;
    private readonly Dictionary<string, CodexActivityPendingCall> pending =
        (cursor?.Calls ?? []).DistinctBy(call => call.Key).Take(MaxPending).ToDictionary(call => call.Key, StringComparer.Ordinal);
    private string? turnId = cursor?.TurnId;
    private string? contextTurn = cursor?.ContextTurn;
    private string? contextModel = cursor?.Model;
    private string? contextEffort = cursor?.Effort;
    private string? lastVerifiedTurn = cursor?.LastVerifiedTurn;

    internal List<CodexActivityLogEvent> Events { get; } = [];
    internal bool ParseGap { get; set; } = cursor?.ParseGap ?? false;
    internal CodexActivityLogCursor State => new(turnId, pending.Values.ToArray(), ParseGap,
        contextTurn, contextModel, contextEffort, lastVerifiedTurn);

    internal static bool LooksRelevant(ReadOnlySpan<byte> prefix) =>
        prefix.IndexOf("\"turn_context\""u8) >= 0 ||
        prefix.IndexOf("\"task_started\""u8) >= 0 || prefix.IndexOf("\"turn_started\""u8) >= 0 ||
        prefix.IndexOf("\"task_complete\""u8) >= 0 || prefix.IndexOf("\"turn_complete\""u8) >= 0 ||
        prefix.IndexOf("\"turn_completed\""u8) >= 0 || prefix.IndexOf("\"turn_aborted\""u8) >= 0 ||
        prefix.IndexOf("\"turn_failed\""u8) >= 0 || prefix.IndexOf("\"shutdown_complete\""u8) >= 0 ||
        prefix.IndexOf("\"SubAgentActivity\""u8) >= 0 || prefix.IndexOf("\"CollabAgentToolCall\""u8) >= 0 ||
        prefix.IndexOf("\"collab_"u8) >= 0 || prefix.IndexOf("\"thread_settings_applied\""u8) >= 0 ||
        prefix.IndexOf("\"spawn_agent\""u8) >= 0 || prefix.IndexOf("\"followup_task\""u8) >= 0 ||
        prefix.IndexOf("\"send_input\""u8) >= 0 || prefix.IndexOf("\"wait_agent\""u8) >= 0 ||
        prefix.IndexOf("\"request_user_input\""u8) >= 0 || prefix.IndexOf("\"function_call_output\""u8) >= 0 ||
        prefix.IndexOf("\"custom_tool_call_output\""u8) >= 0;

    // Generic results can contain large output from unrelated tools. A result only matters when
    // its short call identifier matches a relevant pending request in this owner.
    internal bool ShouldRead(ReadOnlySpan<byte> prefix)
    {
        if (prefix.IndexOf("\"function_call_output\""u8) < 0 && prefix.IndexOf("\"custom_tool_call_output\""u8) < 0)
            return LooksRelevant(prefix);
        var field = prefix.IndexOf("\"call_id\""u8);
        if (field < 0) return false;
        var rest = prefix[(field + 9)..];
        var separator = rest.IndexOf((byte)':');
        if (separator < 0) return false;
        rest = rest[(separator + 1)..];
        var quote = rest.IndexOf((byte)'"');
        if (quote < 0) return false;
        rest = rest[(quote + 1)..];
        var end = rest.IndexOf((byte)'"');
        return end is > 0 and <= 160 && pending.ContainsKey(Encoding.UTF8.GetString(rest[..end]));
    }

    internal void ReadVerifiedResponse(JsonElement payload, CodexHistoryResponse response)
    {
        var responseTurn = Identifier(payload, "turn_id");
        if (responseTurn is null || lastVerifiedTurn == responseTurn) return;
        lastVerifiedTurn = responseTurn;
        Events.Add(new("modelResponse", response.At, responseTurn, responseTurn, Model: response.Model,
            Effort: response.Effort ?? (responseTurn == contextTurn ? contextEffort : null), Evidence: "responseOwner"));
    }

    internal void Read(string owner, string? type, JsonElement payload, DateTimeOffset at, long offset,
        bool explicitOwner, bool needsOwnedTurn)
    {
        var itemTurn = Identifier(payload, "turn_id") ??
            Identifier(Object(payload, "internal_chat_message_metadata_passthrough"), "turn_id") ?? turnId;
        var model = itemTurn is not null && itemTurn == contextTurn ? contextModel : null;
        var effort = itemTurn is not null && itemTurn == contextTurn ? contextEffort : null;
        if (type == "turn_context")
        {
            contextTurn = Identifier(payload, "turn_id");
            contextModel = Label(payload, "model");
            contextEffort = ReadEffort(payload);
            if (contextTurn is null) return;
            turnId = contextTurn;
            Events.Add(new("turnContext", at, contextTurn, contextTurn, Model: contextModel, Effort: contextEffort,
                Evidence: "turnContext", NeedsOwnedTurn: needsOwnedTurn));
            return;
        }
        if (type == "response_item")
        {
            ReadTool(payload, at, itemTurn, model, effort, needsOwnedTurn);
            return;
        }
        if (type != "event_msg") return;

        var kind = String(payload, "type");
        var explicitTurn = Identifier(payload, "turn_id");
        var unique = "line-" + offset.ToString(CultureInfo.InvariantCulture);
        switch (kind)
        {
            case "task_started" or "turn_started":
                turnId = explicitTurn;
                if (!needsOwnedTurn || explicitTurn is not null)
                    Events.Add(new("turnStart", at, explicitTurn ?? unique, explicitTurn,
                        Evidence: "rolloutTurn", NeedsOwnedTurn: needsOwnedTurn));
                break;
            case "task_complete" or "turn_complete" or "turn_completed" or "turn_aborted" or "turn_failed":
                var outcome = kind == "turn_aborted" ? "aborted" : kind == "turn_failed" ? "failed" : "complete";
                if (!needsOwnedTurn || explicitTurn is not null)
                    Events.Add(new("turnEnd", at, explicitTurn ?? unique, explicitTurn,
                        Evidence: outcome, NeedsOwnedTurn: needsOwnedTurn));
                if (turnId == explicitTurn) turnId = null;
                break;
            case "shutdown_complete" when !needsOwnedTurn:
                Events.Add(new("sessionEnd", at, unique, Evidence: "shutdown"));
                turnId = null;
                break;
            case "collab_waiting_begin" or "collab_waiting_end":
                var waitKey = Identifier(payload, "call_id");
                // Ownerless compatibility events with no call or turn cannot be paired safely.
                if (!needsOwnedTurn || explicitTurn is not null)
                    Events.Add(new(kind == "collab_waiting_begin" ? "agentWaitStart" : "agentWaitEnd", at,
                        waitKey ?? (explicitTurn is null ? unique : "wait-" + explicitTurn),
                        itemTurn, Evidence: "collaborationEvent", NeedsOwnedTurn: needsOwnedTurn));
                break;
            case "collab_agent_spawn_end" when !needsOwnedTurn:
                AddCompatibilityResult(payload, owner, "new_thread_id", "spawnResult", at, itemTurn, unique);
                break;
            case "collab_agent_interaction_end" when !needsOwnedTurn:
                AddCompatibilityResult(payload, owner, "receiver_thread_id", "followupResult", at, itemTurn, unique);
                break;
            case "item_completed" when !needsOwnedTurn:
                ReadCompletedItem(Object(payload, "item"), owner, at, itemTurn, unique);
                break;
            case "thread_settings_applied" when explicitOwner:
                var settings = Object(payload, "thread_settings");
                if (Integer(settings, "effective_max_concurrent_threads_per_session") is > 0 and <= 1024 and var limit)
                    Events.Add(new("slotLimit", at, unique, itemTurn, Value: (int)limit, Evidence: "effectiveThreadSettings"));
                break;
        }
    }

    private void ReadTool(JsonElement item, DateTimeOffset at, string? turn, string? model, string? effort, bool needsOwnedTurn)
    {
        var type = String(item, "type");
        var key = Identifier(item, "call_id");
        if (key is null) return;
        if (type is "function_call_output" or "custom_tool_call_output")
        {
            if (pending.Remove(key, out var call))
                ReadToolResult(item, at, call);
            return;
        }
        if (type is not ("function_call" or "custom_tool_call")) return;
        if (needsOwnedTurn && (turn is null || Identifier(item, "turn_id") is null &&
            Identifier(Object(item, "internal_chat_message_metadata_passthrough"), "turn_id") is null))
            return;

        var kind = String(item, "name") switch
        {
            "spawn_agent" => "spawn",
            "followup_task" or "send_input" => "followup",
            "wait_agent" => "agentWait",
            "request_user_input" => "inputWait",
            _ => null
        };
        if (kind is null) return;
        if (kind != "inputWait" && String(item, "namespace") is { Length: > 0 } space &&
            space != "collaboration" && !space.StartsWith("multi_agent", StringComparison.Ordinal))
            return;

        string? target = null;
        string? child = null;
        string? requestedModel = null;
        string? requestedEffort = null;
        string? role = null;
        if (kind is "spawn" or "followup")
        {
            using var arguments = ParseObject(String(item, type == "custom_tool_call" ? "input" : "arguments"), MaximumArguments);
            if (arguments is { } json)
            {
                var value = json.RootElement;
                if (kind == "spawn")
                {
                    target = Target(value, "task_name") ?? Target(value, "agent_name");
                    requestedModel = Label(value, "model");
                    requestedEffort = ReadEffort(value);
                    role = Label(value, "agent_type") ?? Label(value, "role");
                }
                else
                {
                    child = Child(value, "target") ?? Child(value, "id");
                    target = child is null ? Target(value, "target") ?? Target(value, "id") : null;
                }
            }
        }

        if (pending.Count >= MaxPending && !pending.ContainsKey(key))
        {
            pending.Remove(pending.Keys.First());
            ParseGap = true;
        }
        pending[key] = new(key, kind, turn, child, target, needsOwnedTurn);
        Events.Add(new(kind is "agentWait" or "inputWait" ? kind + "Start" : kind + "Request",
            at, key, turn, child, model, effort, requestedModel, requestedEffort, role,
            Evidence: "toolRequest", Target: target, NeedsOwnedTurn: needsOwnedTurn));
    }

    private void ReadToolResult(JsonElement item, DateTimeOffset at, CodexActivityPendingCall call)
    {
        if (call.Kind is "agentWait" or "inputWait")
        {
            Events.Add(new(call.Kind + "End", at, call.Key, call.TurnId, Evidence: "toolCompleted",
                NeedsOwnedTurn: call.NeedsOwnedTurn));
            return;
        }

        var raw = String(item, "output");
        using var output = ParseObject(raw, MaximumOutput);
        if (call.Kind == "spawn")
        {
            // Current clients acknowledge the task by alias; the SubAgentActivity record binds its actual thread.
            if (output is not { } parsed) return;
            var child = Child(parsed.RootElement, "agent_id") ?? Child(parsed.RootElement, "agentId");
            var target = Target(parsed.RootElement, "task_name") ?? call.Target;
            if (child is not null || Target(parsed.RootElement, "task_name") is not null)
                Events.Add(new("spawnResult", at, call.Key, call.TurnId, child, Evidence: "toolCompleted", Target: target,
                    NeedsOwnedTurn: call.NeedsOwnedTurn));
        }
        else if (call.Kind == "followup")
        {
            // The current follow-up tool emits an empty acknowledgment. Structured errors or free text
            // do not establish that the existing agent accepted an assignment.
            if (raw?.Length == 0)
                Events.Add(new("followupResult", at, call.Key, call.TurnId, call.RelatedId,
                    Evidence: "toolCompleted", Target: call.Target, NeedsOwnedTurn: call.NeedsOwnedTurn));
            else if (output is { } completed && (Child(completed.RootElement, "agent_id") ??
                     Child(completed.RootElement, "agentId")) is { } targetId)
                Events.Add(new("followupResult", at, call.Key, call.TurnId, targetId,
                    Evidence: "toolCompleted", Target: call.Target, NeedsOwnedTurn: call.NeedsOwnedTurn));
        }
    }

    private void ReadCompletedItem(JsonElement item, string owner, DateTimeOffset at, string? turn, string unique)
    {
        var kind = String(item, "type");
        var call = Identifier(item, "id");
        if (kind == "SubAgentActivity" && Child(item, "agent_thread_id") is { } child && !SameId(child, owner))
        {
            var target = Target(item, "agent_path");
            switch (String(item, "kind"))
            {
                case "started":
                    Events.Add(new("spawnResult", at, call ?? unique, turn, child,
                        Label(item, "model"), ReadEffort(item), Evidence: "subAgentActivity", Target: target));
                    break;
                case "interacted":
                    if (call is not null && pending.TryGetValue(call, out var matched) && matched.Kind == "followup")
                        Events.Add(new("followupResult", at, call, matched.TurnId, child, Evidence: "subAgentActivity", Target: target));
                    // Even when an interaction is not a follow-up, it still supplies identity evidence.
                    if (target is not null)
                        Events.Add(new("agentIdentity", at, call ?? unique, turn, child, Evidence: "subAgentActivity", Target: target));
                    break;
                case "completed" or "interrupted":
                    Events.Add(new("agentEnd", at, call ?? unique, turn, child, Evidence: String(item, "kind"), Target: target));
                    break;
            }
        }
        else if (kind == "CollabAgentToolCall" && call is not null && String(item, "tool") == "wait" &&
            String(item, "status") == "completed" && pending.TryGetValue(call, out var waiting) && waiting.Kind == "agentWait")
        {
            pending.Remove(call);
            Events.Add(new("agentWaitEnd", at, call, waiting.TurnId, Evidence: "collaborationEvent"));
        }
    }

    private void AddCompatibilityResult(JsonElement item, string owner, string childField, string kind,
        DateTimeOffset at, string? turn, string unique)
    {
        if (Child(item, childField) is not { } child || SameId(child, owner)) return;
        Events.Add(new(kind, at, Identifier(item, "call_id") ?? unique, turn, child,
            Evidence: "collaborationEvent", Target: Target(item, "agent_path")));
    }

    private static JsonDocument? ParseObject(string? raw, int maximum)
    {
        if (raw is not { Length: > 1 } || raw.Length > maximum || !raw.AsSpan().TrimStart().StartsWith("{")) return null;
        JsonDocument? parsed = null;
        try
        {
            parsed = JsonDocument.Parse(raw);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object) return parsed;
        }
        catch (JsonException)
        {
            // A malformed application result cannot establish an identity or settings.
        }
        parsed?.Dispose();
        return null;
    }

    private static string? Identifier(JsonElement payload, string key) =>
        Label(payload, key) is { } value && value.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '_' or '-' or '.' or ':') ? value : null;

    private static string? Child(JsonElement payload, string key) =>
        Guid.TryParseExact(String(payload, key), "D", out var id) ? id.ToString("D") : null;

    private static string? Target(JsonElement payload, string key) =>
        Label(payload, key) is { } value && value.All(character => char.IsAsciiLetterOrDigit(character) ||
            character is '_' or '-' or '.' or '/') ? value : null;
}
