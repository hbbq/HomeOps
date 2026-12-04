using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexRolloutFacts(CodexTurn? Turn, DateTimeOffset? LastActivityAt, string? Model,
    string? Effort, DateTimeOffset? ModelAt, string? Activity, DateTimeOffset? ActivityAt,
    string? Lifecycle, DateTimeOffset? LifecycleAt, CodexRolloutUsage? Usage, IReadOnlyList<CodexRolloutTask> Tasks,
    bool Complete, DateTimeOffset? ObservedAt = null, DateTimeOffset? WorkActivityAt = null);

internal sealed record CodexRolloutUsage(long Responses, long Input, long CachedInput, long Output, long Reasoning,
    DateTimeOffset? EventAt, string Coverage);

internal sealed record CodexRolloutTask(string ParentId, string? ChildId, string? AgentPath, string Kind,
    string? Text, DateTimeOffset At);

internal sealed class CodexRolloutReader(TimeProvider clock) : ICodexRolloutReader
{
    private const int CycleBytes = 2 * 1024 * 1024;
    private const int ChunkBytes = 192 * 1024;
    private const int TailBytes = 80 * 1024;
    private const int FirstPassBytes = 32 * 1024;
    private const int MaxTaskCharacters = 2 * 1024 * 1024;
    internal const int MarkerBytes = 64;
    private const int MaxFiles = 256;
    private const int MaxResponsesPerFile = 12_000;
    private const int MaxResponses = 80_000;
    private const int MaxTasksPerFile = 64;
    private const int MaxTaskLength = 1536;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, Rollout> _rollouts = new(PathComparer);
    private string? _home;
    private int _responses;
    private bool _includeTaskText;
    private int _taskCharacters;
    private int _rotation;

    public CodexRolloutBatch Read(string home, IReadOnlyList<CodexThreadRecord> candidates, bool includeTaskText,
        CancellationToken token)
    {
        if (!PathComparer.Equals(home, _home) || includeTaskText && !_includeTaskText)
        {
            _rollouts.Clear();
            _responses = 0;
            _taskCharacters = 0;
            _rotation = 0;
            _home = home;
        }
        _includeTaskText = includeTaskText;

        var threads = new Dictionary<string, CodexRolloutFacts>(StringComparer.OrdinalIgnoreCase);
        var selected = candidates.Where(candidate => candidate.RolloutPath is not null).Take(MaxFiles).ToArray();
        var paths = selected.Select(candidate => candidate.RolloutPath!).ToHashSet(PathComparer);
        foreach (var path in _rollouts.Keys.Where(path => !paths.Contains(path)).ToArray())
            Forget(path);

        var complete = selected.Length == candidates.Count;
        var error = complete ? null : "partialCoverage";
        var budget = CycleBytes;
        var now = clock.GetUtcNow();
        var priority = Math.Min(8, selected.Length);
        var remaining = selected.Length - priority;
        var start = remaining == 0 ? 0 : _rotation % remaining;
        var visited = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            for (var index = 0; index < selected.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var candidate = selected[index < priority ? index : priority + (index - priority + start) % remaining];
                var path = candidate.RolloutPath!;
                if (_rollouts.TryGetValue(path, out var current))
                    ExpireText(current, includeTaskText, now);
                if (budget >= FirstPassBytes)
                {
                    var allowance = Math.Min(budget, (index < priority ? 128 : 64) * 1024);
                    var initialAllowance = allowance;
                    try
                    {
                        ReadCandidate(home, candidate, path, includeTaskText, now, buffer, ref allowance, token);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        // A moved file may still be listed in the database. Keep its old observation.
                        error ??= "fileUnavailable";
                        if (_rollouts.TryGetValue(path, out var previous))
                            previous.CaughtUp = false;
                    }
                    budget -= initialAllowance - allowance;
                    if (index >= priority)
                        visited++;
                }
                else
                {
                    error ??= "readBudget";
                }

                if (_rollouts.TryGetValue(path, out var state) && state.MetaVerified && SameId(state.Id, candidate.Id))
                {
                    threads[candidate.Id] = Snapshot(state, includeTaskText, now, candidate.IndexedTokens);
                    complete &= threads[candidate.Id].Complete;
                }
                else
                    complete = false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        _rotation = remaining == 0 ? 0 : (start + visited) % remaining;
        return new(threads, complete && error is null, error);
    }

    private void ReadCandidate(string home, CodexThreadRecord candidate, string path, bool includeText,
        DateTimeOffset now, byte[] buffer, ref int budget, CancellationToken token)
    {
        using var stream = OpenVerified(home, path, out var identity, out var creation);
        var length = stream.Length;
        if (!_rollouts.TryGetValue(path, out var state) || !SameId(state.Id, candidate.Id) || state.Creation != creation ||
            state.Identity != identity || length < state.LastLength || !CheckMarker(stream, state.Prefix, ref budget) ||
            !CheckMarker(stream, state.Anchor, ref budget))
        {
            Forget(path);
            _rollouts[path] = state = new(candidate.Id, candidate.AgentPath, creation, identity);
        }

        var reserved = budget >= MarkerBytes * 2 ? MarkerBytes * 2 : 0;
        budget -= reserved;
        try
        {
            if (!state.MetaVerified && !state.Head.PastFirstLine)
            {
                var metadataBudget = state.Head.DeferredBytes == 0 ? FirstPassBytes : budget;
                Scan(stream, state, state.Head, length, Math.Min(metadataBudget, budget), buffer, ref budget,
                    includeText, now, token, stopAfterMeta: true);
            }

            if (state.MetaVerified)
            {
                if (state.Tail is null && length - state.Head.Offset > 2 * TailBytes)
                {
                    state.Tail = new Cursor
                    {
                        Offset = length - TailBytes,
                        DiscardLine = true,
                        PastFirstLine = true,
                        AlignTail = true
                    };
                }

                if (state.Tail is { } tail)
                    Scan(stream, state, tail, length, budget, buffer, ref budget, includeText, now, token);

                // Start with the live tail. Backfill then joins it at a confirmed line boundary.
                var headLimit = state.TailJoin ?? length;
                if (state.Tail is null || state.Head.Offset < headLimit)
                    Scan(stream, state, state.Head, headLimit, budget, buffer, ref budget, includeText, now, token);
            }
        }
        finally
        {
            budget += reserved;
        }

        state.LastLength = length;
        var lastOffset = Math.Max(state.Head.Offset, state.Tail?.Offset ?? 0);
        if (state.Prefix is null && lastOffset > 0)
            state.Prefix = MakeMarker(stream, 0, (int)Math.Min(lastOffset, MarkerBytes), ref budget);
        if (state.Anchor is null || state.Anchor.Value.Offset + state.Anchor.Value.Length != lastOffset)
        {
            var bytes = (int)Math.Min(lastOffset, MarkerBytes);
            state.Anchor = MakeMarker(stream, lastOffset - bytes, bytes, ref budget);
        }
        var live = state.Tail ?? state.Head;
        state.CaughtUp = state.MetaVerified && (state.Tail is null ||
            state.TailJoin is { } join && state.Head.Offset >= join) &&
            (live.Offset == length || live.ObservedThrough == length);
        state.ObservedAt = now;
    }

    private void Scan(FileStream stream, Rollout state, Cursor cursor, long end, int slice, byte[] buffer,
        ref int budget, bool includeText, DateTimeOffset now, CancellationToken token, bool stopAfterMeta = false)
    {
        if (slice <= 0 || cursor.Offset >= end || cursor.ObservedThrough == end)
            return;

        stream.Position = cursor.Offset;
        var requested = (int)Math.Min(Math.Min(end - cursor.Offset, slice), ChunkBytes);
        var start = cursor.Offset;
        var count = ReadBlock(stream, buffer.AsSpan(0, requested), token);
        budget -= count;
        var offset = 0;
        while (offset < count)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
            if (newline < 0)
                break;

            if (!cursor.DiscardLine)
                Consume(buffer.AsMemory(offset, newline - offset), state, !cursor.PastFirstLine, includeText, now);
            cursor.PastFirstLine = true;
            cursor.DiscardLine = false;
            offset = newline + 1;
            cursor.Offset = start + offset;
            cursor.DeferredBytes = 0;
            if (cursor.AlignTail)
            {
                cursor.AlignTail = false;
                state.TailJoin = cursor.Offset;
            }
            if (stopAfterMeta)
                return;
        }

        if (offset == count)
            return;
        if (cursor.DiscardLine || (offset == 0 && count >= FirstPassBytes - MarkerBytes * 2 &&
            (count == ChunkBytes || (count >= 60 * 1024 && start + count < end && count <= cursor.DeferredBytes))))
        {
            // An oversized line may exceed the bytes reserved for one file. Recover alignment
            // without retaining its bytes, and disclose when a needed record could be missing.
            if (!cursor.DiscardLine && (stopAfterMeta || RequiredRecord(buffer.AsSpan(0, Math.Min(count, 240)))))
                state.ParseGap = true;
            cursor.DiscardLine = true;
            cursor.Offset = start + count;
        }
        else if (offset == 0 && cursor.Offset == start)
            cursor.DeferredBytes = Math.Max(cursor.DeferredBytes, count);

        if (start + count == end)
        {
            cursor.ObservedThrough = end;
            if (!stopAfterMeta && (cursor.Offset != end || cursor.DiscardLine))
                state.PartialLineAt = end;
        }
    }

    internal static int ReadBlock(FileStream stream, Span<byte> buffer, CancellationToken token)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            var size = stream.Read(buffer[count..]);
            if (size == 0)
                break;
            count += size;
        }
        return count;
    }

    private void Consume(ReadOnlyMemory<byte> line, Rollout state, bool first, bool includeText, DateTimeOffset now)
    {
        var prefix = line.Span[..Math.Min(line.Length, 200)];
        var detailRelevant = first || LooksRelevant(prefix);
        if (line.IsEmpty || (!detailRelevant && prefix.IndexOf("\"response_item\""u8) < 0))
            return;

        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            var payload = Object(row, "payload");
            var type = String(row, "type");
            if (first)
            {
                state.MetaVerified = type == "session_meta" && SameId(String(payload, "id"), state.Id);
                if (state.MetaVerified)
                {
                    state.Created = Time(payload, "timestamp");
                    state.OwnOrdinal = Integer(payload, "subagent_history_start_ordinal");
                    state.AmbiguousOrigin = String(payload, "forked_from_id") is not null ||
                        (String(payload, "history_mode") != "paginated" && String(payload, "parent_thread_id") is not null);
                }
                return;
            }

            if (!state.MetaVerified || Time(row, "timestamp") is not { } at ||
                at > now.AddMinutes(1) || at < state.Created)
                return;

            var owner = String(payload, "thread_id") ?? String(payload, "sender_thread_id");
            if (owner is not null && !SameId(owner, state.Id))
                return;
            if (type == "token_usage_record")
            {
                // Both copied and replayed records preserve the response's original owner.
                if (owner is not null)
                    ReadUsage(payload, state, at);
                return;
            }

            if (owner is null && !CanReadOwnerless(row, state.OwnOrdinal, state.AmbiguousOrigin))
                return;

            switch (type)
            {
                case "turn_context":
                    SetContext(state, payload, at);
                    break;
                case "event_msg":
                    ReadEvent(state, payload, at, includeText && now - at <= TimeSpan.FromHours(24));
                    break;
                case "response_item":
                    ReadTool(state, payload, at, includeText && now - at <= TimeSpan.FromHours(24));
                    break;
            }
        }
        catch (JsonException)
        {
            if (detailRelevant) state.ParseGap = true;
        }
    }

    private static bool LooksRelevant(ReadOnlySpan<byte> prefix) =>
        prefix.IndexOf("\"session_meta\""u8) >= 0 || prefix.IndexOf("\"turn_context\""u8) >= 0 ||
        prefix.IndexOf("\"token_usage_record\""u8) >= 0 || prefix.IndexOf("\"event_msg\""u8) >= 0 ||
        (prefix.IndexOf("\"response_item\""u8) >= 0 && prefix.IndexOf("\"function_call"u8) >= 0);

    private static bool RequiredRecord(ReadOnlySpan<byte> prefix) =>
        prefix.IndexOf("\"turn_context\""u8) >= 0 || prefix.IndexOf("\"token_usage_record\""u8) >= 0 ||
        prefix.IndexOf("\"task_started\""u8) >= 0 || prefix.IndexOf("\"task_complete\""u8) >= 0 ||
        prefix.IndexOf("\"collab_"u8) >= 0 || prefix.IndexOf("\"spawn_agent\""u8) >= 0 ||
        prefix.IndexOf("\"followup_task\""u8) >= 0;

    private void ReadUsage(JsonElement payload, Rollout state, DateTimeOffset at)
    {
        if (ReadResponse(payload, at) is not { } usage)
        {
            state.UsageGap = true;
            return;
        }

        var key = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(usage.ResponseId)).AsSpan(0, 16));
        if (state.Responses.Contains(key))
            return;
        if (state.Responses.Count >= MaxResponsesPerFile || _responses >= MaxResponses)
        {
            state.UsageGap = true;
            return;
        }

        state.Responses.Add(key);
        _responses++;
        state.Input += usage.Input;
        state.CachedInput += usage.CachedInput;
        state.Output += usage.Output;
        state.Reasoning += usage.Reasoning;
        if (state.UsageAt is null || at >= state.UsageAt)
            state.UsageAt = at;
        if (usage.Model is { } model && (state.ResponseModelAt is null || at >= state.ResponseModelAt))
        {
            state.ResponseModel = model;
            state.ResponseModelAt = at;
            state.ResponseModelTurn = Label(payload, "turn_id");
        }
        Touch(state, at);
        TouchWork(state, at);
    }

    internal static bool CanReadOwnerless(JsonElement row, long? ownOrdinal, bool ambiguousOrigin) =>
        ownOrdinal is { } boundary ? Integer(row, "ordinal") is { } ordinal && ordinal >= boundary : !ambiguousOrigin;

    internal static CodexHistoryResponse? ReadResponse(JsonElement payload, DateTimeOffset at)
    {
        var rid = String(payload, "response_id");
        var usage = Object(payload, "usage");
        if (rid is not { Length: > 0 and <= 240 } || rid.Any(char.IsControl) ||
            Counter(usage, "input_tokens") is not { } input || Counter(usage, "output_tokens") is not { } output ||
            Counter(usage, "cached_input_tokens") is not { } cached ||
            Counter(usage, "reasoning_output_tokens") is not { } reasoning ||
            Integer(usage, "total_tokens") != input + output || cached > input || reasoning > output)
            return null;

        return new(rid, at, Label(payload, "model"), ReadEffort(payload), input, cached, output, reasoning);
    }

    internal static string? ReadEffort(JsonElement payload) => Label(payload, "effort") ?? Label(payload, "reasoning_effort");

    private static void SetContext(Rollout state, JsonElement payload, DateTimeOffset at)
    {
        if ((state.ContextAt is null || at >= state.ContextAt) && Label(payload, "model") is { } model)
        {
            state.Model = model;
            state.Effort = ReadEffort(payload);
            state.ContextAt = at;
            state.ContextTurn = Label(payload, "turn_id");
        }
        Touch(state, at);
    }

    private void ReadEvent(Rollout state, JsonElement payload, DateTimeOffset at, bool includeText)
    {
        var kind = String(payload, "type");
        var turnId = Label(payload, "turn_id");
        if (kind is "task_started" or "turn_started" or "task_complete" or "turn_complete" or
            "turn_completed" or "turn_aborted" or "turn_failed" or "collab_waiting_begin" or
            "collab_waiting_end" or "collab_agent_spawn_end" or "collab_agent_interaction_end" or
            "agent_message" or "agent_reasoning" or "user_message" or "item_completed")
            TouchWork(state, at);
        switch (kind)
        {
            case "task_started" or "turn_started":
                SetTurn(state, turnId, "inProgress", Epoch(payload, "started_at") ?? at, null, null, at);
                break;
            case "task_complete" or "turn_complete" or "turn_completed":
                SetTurn(state, turnId, "completed", Epoch(payload, "started_at"), Epoch(payload, "completed_at") ?? at,
                    Integer(payload, "duration_ms"), at);
                break;
            case "turn_aborted":
                SetTurn(state, turnId, "interrupted", null, at, null, at);
                break;
            case "turn_failed":
                SetTurn(state, turnId, "failed", null, at, null, at);
                break;
            case "collab_waiting_begin":
                SetActivity(state, "waitingOnAgent", at);
                break;
            case "collab_waiting_end":
                SetActivity(state, null, at);
                break;
            case "shutdown_complete":
                state.ClosedAt = state.ClosedAt is { } closed && closed > at ? closed : at;
                break;
            case "collab_agent_spawn_end":
                SetTaskFromEvent(state, Label(payload, "new_thread_id"), payload, "spawn", at, includeText);
                break;
            case "collab_agent_interaction_end":
                SetTaskFromEvent(state, Label(payload, "receiver_thread_id"), payload, "followup", at, includeText);
                break;
            case "item_completed":
                var item = Object(payload, "item");
                if (String(item, "type") == "SubAgentActivity" &&
                    Label(item, "agent_thread_id") is { } child && Label(item, "agent_path") is { } path)
                {
                    if (state.AgentIds.TryGetValue(path, out var previousChild))
                    {
                        if (!SameId(child, previousChild))
                            state.AgentIds[path] = "";
                    }
                    else if (state.AgentIds.Count < MaxFiles)
                        state.AgentIds[path] = child;
                }
                break;
        }
        Touch(state, at);
    }

    private void SetTaskFromEvent(Rollout state, string? child, JsonElement payload, string kind,
        DateTimeOffset at, bool includeText)
    {
        if (child is null)
            return;
        var call = Label(payload, "call_id");
        var task = new CodexRolloutTask(state.Id, child, null, kind, includeText ? TaskText(payload, "prompt") : null, at);
        RememberTask(state, call ?? kind + child + at.UtcTicks, task);
    }

    private void ReadTool(Rollout state, JsonElement payload, DateTimeOffset at, bool includeText)
    {
        var kind = String(payload, "type");
        if (kind is "function_call" or "function_call_output" or "custom_tool_call" or
            "custom_tool_call_output" or "message" or "reasoning")
            TouchWork(state, at);
        var call = Label(payload, "call_id");
        if (kind == "function_call_output" && call is not null)
        {
            if (string.Equals(call, state.WaitCall, StringComparison.Ordinal))
            {
                state.WaitCall = null;
                SetActivity(state, null, at);
            }
            if (state.Tasks.TryGetValue(call, out var task))
            {
                var response = String(payload, "output");
                if (response is { Length: > 0 and <= 4096 } && response[0] == '{')
                {
                    using var document = JsonDocument.Parse(response);
                    var output = document.RootElement;
                    var child = Label(output, "agent_id") ?? Label(output, "agentId");
                    var path = Label(output, "task_name");
                    state.Tasks[call] = task with { ChildId = child ?? task.ChildId, AgentPath = path ?? task.AgentPath };
                }
            }
            return;
        }

        var name = String(payload, "name");
        if (kind != "function_call" || call is null || name is not
            ("spawn_agent" or "followup_task" or "send_input" or "wait_agent"))
            return;
        if (name == "wait_agent")
        {
            if (state.ActivityAt is null || at >= state.ActivityAt)
                state.WaitCall = call;
            SetActivity(state, "waitingOnAgent", at);
            return;
        }

        var arguments = String(payload, "arguments");
        if (arguments is null or { Length: > ChunkBytes })
            return;
        using var parsed = JsonDocument.Parse(arguments);
        var args = parsed.RootElement;
        var target = Label(args, "target") ?? Label(args, "id");
        var childId = Guid.TryParse(target, out _) ? target : null;
        var agent = name == "spawn_agent" ? Label(args, "task_name") ?? Label(args, "agent_name") : target;
        if (childId is null && agent is not null && !agent.StartsWith('/'))
            agent = (state.AgentPath ?? "/root").TrimEnd('/') + "/" + agent;
        var text = includeText ? TaskText(args, "message") : null;
        RememberTask(state, call, new(state.Id, childId, agent, name == "spawn_agent" ? "spawn" : "followup", text, at));
    }

    private void RememberTask(Rollout state, string key, CodexRolloutTask task)
    {
        if (state.Tasks.TryGetValue(key, out var existing))
        {
            // Compatibility events can resolve a tool call without carrying the prompt.
            _taskCharacters -= existing.Text?.Length ?? 0;
            task = task with { Text = task.Text ?? existing.Text, AgentPath = task.AgentPath ?? existing.AgentPath,
                ChildId = task.ChildId ?? existing.ChildId };
        }
        else if (state.Tasks.Count >= MaxTasksPerFile)
        {
            var oldest = state.Tasks.MinBy(entry => entry.Value.At);
            if (oldest.Value.At > task.At)
                return;
            _taskCharacters -= oldest.Value.Text?.Length ?? 0;
            state.Tasks.Remove(oldest.Key);
        }
        if (_taskCharacters + (task.Text?.Length ?? 0) > MaxTaskCharacters)
            task = task with { Text = null };
        state.Tasks[key] = task;
        _taskCharacters += task.Text?.Length ?? 0;
    }

    private void ExpireText(Rollout state, bool allowed, DateTimeOffset now)
    {
        foreach (var key in state.Tasks.Where(pair => pair.Value.Text is not null &&
            (!allowed || now - pair.Value.At > TimeSpan.FromHours(24))).Select(pair => pair.Key).ToArray())
        {
            var task = state.Tasks[key];
            _taskCharacters -= task.Text!.Length;
            state.Tasks[key] = task with { Text = null };
        }
    }

    private static void SetTurn(Rollout state, string? id, string outcome, DateTimeOffset? start,
        DateTimeOffset? end, long? duration, DateTimeOffset at)
    {
        if (state.TurnAt is { } current && at < current)
        {
            if (id is not null && state.Turn is { StartedAt: null } known && known.Id == id && start is { } earlier)
                state.Turn = known with { StartedAt = earlier };
            return;
        }

        if (state.Turn is { } prior && prior.Id == id)
            start ??= prior.StartedAt;
        if (start is { } began && end is { } finished && duration is null && finished >= began)
            duration = (long)(finished - began).TotalMilliseconds;
        state.Turn = new(id, outcome, start, end, duration is >= 0 ? duration : null);
        state.TurnAt = at;
        if (state.ActivityAt is null || at >= state.ActivityAt)
            state.WaitCall = null;
        SetActivity(state, null, at);
    }

    private static void SetActivity(Rollout state, string? activity, DateTimeOffset at)
    {
        if (state.ActivityAt is null || at >= state.ActivityAt)
        {
            state.Activity = activity;
            state.ActivityAt = at;
        }
    }

    private static void Touch(Rollout state, DateTimeOffset at)
    {
        if (state.LastAt is null || at > state.LastAt)
            state.LastAt = at;
    }

    private static void TouchWork(Rollout state, DateTimeOffset at)
    {
        if (state.WorkAt is null || at > state.WorkAt) state.WorkAt = at;
    }

    private static CodexRolloutFacts Snapshot(Rollout state, bool includeText, DateTimeOffset now, long? indexedTokens)
    {
        var responseMatches = state.ResponseModelAt is not null &&
            (state.ResponseModelAt >= state.ContextAt || state.ContextAt is null ||
                (state.ResponseModelTurn is not null && state.ResponseModelTurn == state.ContextTurn));
        var tasks = state.Tasks.Values.Select(task =>
        {
            var id = task.AgentPath is { } path && state.AgentIds.TryGetValue(path, out var known) ? known : null;
            return task with
            {
                ChildId = task.ChildId ?? (id is { Length: > 0 } ? id : null),
                AgentPath = id == "" && task.ChildId is null ? null : task.AgentPath,
                Text = includeText && now - task.At <= TimeSpan.FromHours(24) ? task.Text : null
            };
        }).ToArray();
        var complete = state.CaughtUp && !state.ParseGap && state.PartialLineAt != state.LastLength;
        var usageComplete = complete && !state.UsageGap && (state.AmbiguousOrigin || state.OwnOrdinal is not null ||
            indexedTokens is null || state.Input + state.Output >= indexedTokens);
        var usage = state.Responses.Count == 0 ? null : new CodexRolloutUsage(state.Responses.Count, state.Input,
            state.CachedInput, state.Output, state.Reasoning, state.UsageAt, usageComplete ? "complete" : "partial");
        var effort = responseMatches && state.ResponseModelTurn is not null && state.ResponseModelTurn != state.ContextTurn
            ? null : state.Effort;
        return new(state.Turn, state.LastAt, responseMatches ? state.ResponseModel : state.Model,
            effort, responseMatches ? state.ResponseModelAt : state.ContextAt, state.Activity,
            state.ActivityAt, state.LastAt > state.ClosedAt || state.ClosedAt is null ? null : "closed", state.ClosedAt,
            usage, tasks, complete && !state.UsageGap, state.ObservedAt, state.WorkAt);
    }

    internal static FileStream OpenVerified(string home, string path, out FileIdentity? identity, out DateTime creation)
    {
        var file = VerifiedPath(home, path);
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            1, FileOptions.RandomAccess);
        try
        {
            VerifiedPath(home, file);
            identity = OperatingSystem.IsWindows() ? WindowsIdentity(stream.SafeFileHandle, file) : null;
            creation = File.GetCreationTimeUtc(file);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static string VerifiedPath(string home, string path)
    {
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            // SQLite may store the native extended drive path. Refuse device and UNC
            // namespaces, and names whose meaning could change when the prefix is removed.
            const int prefixLength = 4;
            if (path.Length < 7 || !char.IsAsciiLetter(path[4]) || path[5] != ':' || path[6] != '\\' ||
                path.Contains('/') || path[7..].Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
                throw new ArgumentException("Unsupported extended rollout path.", nameof(path));
            path = path[prefixLength..];
        }

        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Unsupported rollout path.", nameof(path));

        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && full.AsSpan(Path.GetPathRoot(full)!.Length).Contains(':'))
            throw new ArgumentException("Alternate rollout streams are unsupported.", nameof(path));
        var roots = new[] { Path.Combine(home, "sessions"), Path.Combine(home, "archived_sessions") };
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!roots.Any(root => full.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) +
            Path.DirectorySeparatorChar, comparison)) ||
            !Path.GetFileName(full).StartsWith("rollout-", StringComparison.Ordinal) ||
            !full.EndsWith(".jsonl", comparison))
            throw new ArgumentException("Rollout path outside the allowed folders.", nameof(path));

        for (string? part = full; part is not null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Rollout path crosses a reparse point.");
        return full;
    }

    private static FileIdentity? WindowsIdentity(SafeFileHandle handle, string expectedPath)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out var identity, (uint)Marshal.SizeOf<FileIdentity>()))
            throw new IOException("Could not verify the rollout file identity.", new Win32Exception());

        var name = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
        if (length >= name.Capacity && length <= 32_767)
        {
            name.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
        }
        var actualPath = name.ToString();
        if (length == 0 || length >= name.Capacity || !actualPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !PathComparer.Equals(expectedPath, actualPath[4..]))
            throw new UnauthorizedAccessException("The opened rollout did not resolve to its verified local path.");

        return identity;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileIdentity info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    private void Forget(string path)
    {
        if (_rollouts.Remove(path, out var previous))
        {
            _responses -= previous.Responses.Count;
            _taskCharacters -= previous.Tasks.Values.Sum(task => task.Text?.Length ?? 0);
        }
    }

    internal static bool CheckMarker(FileStream stream, Marker? marker, ref int budget) =>
        marker is not { } saved || MakeMarker(stream, saved.Offset, saved.Length, ref budget) == saved;

    internal static Marker? MakeMarker(FileStream stream, long offset, int count, ref int budget)
    {
        if (count == 0 || budget < count)
            return null;
        Span<byte> bytes = stackalloc byte[MarkerBytes];
        stream.Position = offset;
        stream.ReadExactly(bytes[..count]);
        budget -= count;
        return new(offset, count, new Guid(SHA256.HashData(bytes[..count]).AsSpan(0, 16)));
    }

    internal static JsonElement Object(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Object ? value : default;

    internal static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string? Label(JsonElement element, string property) =>
        String(element, property) is { Length: > 0 and <= 160 } value && !value.Any(char.IsControl) ? value : null;

    private static string? TaskText(JsonElement element, string property) =>
        String(element, property) is { Length: > 0 } value
            ? value.Length <= MaxTaskLength ? value : value[..(MaxTaskLength - 1)] + "…"
            : null;

    internal static long? Integer(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static long? Counter(JsonElement element, string property) =>
        Integer(element, property) is >= 0 and <= 1_000_000_000_000 and var count ? count : null;

    internal static DateTimeOffset? Time(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var stamp) ? stamp : null;

    private static DateTimeOffset? Epoch(JsonElement element, string property) =>
        Integer(element, property) is > 0 and <= 253402300799 and var seconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    internal static bool SameId(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    internal readonly record struct Marker(long Offset, int Length, Guid Signature);

    private sealed class Cursor
    {
        internal long Offset;
        internal long ObservedThrough = -1;
        internal bool DiscardLine;
        internal bool PastFirstLine;
        internal bool AlignTail;
        internal int DeferredBytes;
    }

    private sealed class Rollout(string id, string? agentPath, DateTime creation, FileIdentity? identity)
    {
        internal readonly string Id = id;
        internal readonly string? AgentPath = agentPath;
        internal readonly DateTime Creation = creation;
        internal readonly FileIdentity? Identity = identity;
        internal readonly Cursor Head = new();
        internal readonly HashSet<Guid> Responses = [];
        internal readonly Dictionary<string, string> AgentIds = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, CodexRolloutTask> Tasks = new(StringComparer.Ordinal);
        internal Cursor? Tail;
        internal long? TailJoin;
        internal Marker? Prefix, Anchor;
        internal long LastLength;
        internal long PartialLineAt = -1;
        internal bool MetaVerified;
        internal bool CaughtUp;
        internal bool ParseGap;
        internal bool UsageGap;
        internal bool AmbiguousOrigin;
        internal long? OwnOrdinal;
        internal DateTimeOffset? Created, LastAt, WorkAt, TurnAt, ActivityAt, ContextAt, ResponseModelAt, UsageAt, ClosedAt, ObservedAt;
        internal string? Activity, WaitCall, Model, Effort, ContextTurn, ResponseModel, ResponseModelTurn;
        internal CodexTurn? Turn;
        internal long Input, CachedInput, Output, Reasoning;
    }
}
