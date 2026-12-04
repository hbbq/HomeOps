using System.Buffers;
using System.Text.Json;
using HomeOps.Api.Operations;
using static HomeOps.Api.Operations.Telemetry.Codex.CodexRolloutReader;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexHistoryMetadata(string Id, string? ParentId, string Relation, string? Cwd,
    string? Role, DateTimeOffset? CreatedAt, string? ActivityOrigin = null, string? ActivityProject = null);

internal sealed record CodexHistoryResponse(string ResponseId, DateTimeOffset At, string? Model, string? Effort,
    long Input, long CachedInput, long Output, long Reasoning, string? Speed = null);

internal sealed record CodexHistoryCursor(
    long Offset = 0, long ScanOffset = 0, long ObservedLength = 0, DateTime Creation = default,
    FileIdentity? Identity = null, Marker? Prefix = null, Marker? Anchor = null,
    bool DiscardingLine = false, bool ParseGap = false, bool SawLegacyUsage = false, bool SawUsage = false,
    string? TurnId = null, string? Model = null, string? Effort = null,
    string? AppliedSpeed = null, string? TurnSpeed = null, CodexActivityLogCursor? Activity = null,
    string[]? ActivityProjects = null);

internal sealed record CodexHistorySlice(CodexHistoryMetadata? Metadata, CodexHistoryCursor Cursor,
    IReadOnlyList<CodexHistoryResponse> Responses, int BytesRead, long TargetLength, bool CaughtUp,
    bool HasGap, bool Reset, IReadOnlyList<CodexActivityLogEvent>? Activity = null, bool ActivityHasGap = false);

internal static class CodexHistoryRollout
{
    internal const int MinByteBudget = 64 * 1024;
    private const int MaxLineBytes = 128 * 1024;
    private const int MaxResponses = 500;
    private const int MaxActivityEvents = 1500;

    internal static CodexHistorySlice Read(string home, string path, CodexHistoryCursor? cursor, int byteBudget,
        CancellationToken token, bool captureActivity = false, CodexActivityProjects? activityProjects = null,
        DateTimeOffset? activityAsOf = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(byteBudget, MinByteBudget);
        token.ThrowIfCancellationRequested();

        using var stream = OpenVerified(home, path, out var identity, out var creation);
        var length = stream.Length;
        var remaining = byteBudget;
        var reset = cursor is not null &&
            (cursor.Identity != identity || cursor.Creation != creation || cursor.ObservedLength > length ||
            cursor.Offset < 0 || cursor.ScanOffset < cursor.Offset || cursor.ScanOffset > cursor.ObservedLength ||
            !CheckMarker(stream, cursor.Prefix, ref remaining) || !CheckMarker(stream, cursor.Anchor, ref remaining));
        var state = reset || cursor is null ? new CodexHistoryCursor(Creation: creation, Identity: identity) : cursor;
        var responses = new List<CodexHistoryResponse>();
        var activity = captureActivity ? new CodexActivityLogReader(state.Activity) : null;
        var classification = activityProjects is null ? null : new ActivityClassification(activityProjects,
            state.ActivityProjects, activityAsOf?.AddMinutes(1));
        CodexHistoryMetadata? metadata = null;
        var buffer = ArrayPool<byte>.Shared.Rent(MaxLineBytes);
        var reserved = 2 * MarkerBytes;
        remaining -= reserved;
        try
        {
            var headerLimit = (int)Math.Min(Math.Min(length, MaxLineBytes), remaining / 2);
            var (headerLength, headerBytes) = ReadHeader(stream, buffer, headerLimit, token);
            remaining -= headerBytes;
            if (headerLength >= 0 && ReadMetadata(path, buffer.AsMemory(0, headerLength), classification) is { } origin)
            {
                metadata = origin.Metadata;
                if (state.Offset == 0)
                    state = state with { Offset = headerLength + 1, ScanOffset = headerLength + 1 };

                state = Scan(stream, state, origin, buffer, length, ref remaining, responses, token, activity, classification);
                if (classification is not null)
                {
                    metadata = metadata with { ActivityProject = classification.Project };
                    state = state with { ActivityProjects = classification.KnownProjects };
                }
            }
            else
            {
                // A missing or unverified header invalidates attribution for the entire file.
                state = state with { Offset = 0, ScanOffset = length };
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        remaining += reserved;
        var anchorAt = state.DiscardingLine ? state.ScanOffset : state.Offset;
        var anchorBytes = (int)Math.Min(anchorAt, MarkerBytes);
        var prefix = state.Prefix ?? MakeMarker(stream, 0, (int)Math.Min(length, MarkerBytes), ref remaining);
        var anchor = state.Anchor is { } prior && prior.Offset + prior.Length == anchorAt
            ? prior : MakeMarker(stream, anchorAt - anchorBytes, anchorBytes, ref remaining);
        state = state with { ObservedLength = length, Prefix = prefix, Anchor = anchor };
        var caughtUp = metadata is not null && state.Offset == length;
        var hasGap = state.ParseGap || metadata is null || state.ScanOffset == length &&
            (!caughtUp || state.SawLegacyUsage && !state.SawUsage);
        var activityHasGap = activity is not null &&
            (activity.ParseGap || metadata is null || state.ScanOffset == length && !caughtUp);
        return new(metadata, state, responses, byteBudget - remaining, length, caughtUp, hasGap, reset,
            activity?.Events, activityHasGap);
    }

    private static (int LineLength, int BytesRead) ReadHeader(FileStream stream, byte[] buffer, int limit,
        CancellationToken token)
    {
        stream.Position = 0;
        var offset = 0;
        while (offset < limit)
        {
            var size = ReadBlock(stream, buffer.AsSpan(offset, Math.Min(32 * 1024, limit - offset)), token);
            var newline = Array.IndexOf(buffer, (byte)'\n', offset, size);
            offset += size;
            if (newline >= 0)
                return (newline, offset);
            if (size == 0)
                break;
        }
        return (-1, offset);
    }

    private static CodexHistoryCursor Scan(FileStream stream, CodexHistoryCursor state, Origin origin, byte[] buffer,
        long length, ref int remaining, List<CodexHistoryResponse> responses, CancellationToken token,
        CodexActivityLogReader? activity, ActivityClassification? classification)
    {
        // An ordinary unfinished last line is reread from its start after the writer appends.
        // Only a permanently oversized line can resume scanning in its interior.
        var position = state.DiscardingLine ? state.ScanOffset : state.Offset;
        var offset = state.Offset;
        var filled = 0;
        var discard = state.DiscardingLine;
        var gap = state.ParseGap;
        var legacy = state.SawLegacyUsage;
        var usage = state.SawUsage;
        var turnId = state.TurnId;
        var model = state.Model;
        var effort = state.Effort;
        var appliedSpeed = state.AppliedSpeed;
        var turnSpeed = state.TurnSpeed;
        var lineLimit = Math.Min(MaxLineBytes, remaining);
        stream.Position = position;

        while (position < length && remaining > 0 && !ReachedRecordLimit(responses, activity))
        {
            var amount = (int)Math.Min(Math.Min(remaining, length - position), lineLimit - filled);
            var count = ReadBlock(stream, buffer.AsSpan(filled, amount), token);
            remaining -= count;
            if (count < amount)
                throw new IOException("Rollout changed while reading.");

            var firstByte = position - filled;
            position += count;
            filled += count;
            var start = 0;
            var newline = Array.IndexOf(buffer, (byte)'\n', start, filled);
            while (newline >= 0)
            {
                if (!discard)
                {
                    ReadLine(buffer.AsMemory(start, newline - start), origin, ref gap, ref legacy, ref usage,
                        ref turnId, ref model, ref effort, ref appliedSpeed, ref turnSpeed, responses,
                        activity, firstByte + start, classification);
                }

                discard = false;
                start = newline + 1;
                offset = firstByte + start;
                if (ReachedRecordLimit(responses, activity))
                {
                    position = offset;
                    break;
                }
                newline = Array.IndexOf(buffer, (byte)'\n', start, filled - start);
            }

            filled -= start;
            if (ReachedRecordLimit(responses, activity))
                break;
            if (discard || filled == lineLimit && position < length)
            {
                if (!discard)
                {
                    var prefix = buffer.AsSpan(start, Math.Min(filled, 200));
                    gap |= IsHistoryRecord(prefix) || prefix.IndexOf("\"type\":"u8) < 0;
                    if (activity is not null)
                        activity.ParseGap |= prefix.IndexOf("\"type\":"u8) < 0 ||
                            activity.ShouldRead(buffer.AsSpan(start, Math.Min(filled, CodexActivityLogReader.PrefixLength)));
                }
                discard = true;
                filled = 0;
            }
            if (filled > 0 && start > 0)
                buffer.AsSpan(start, filled).CopyTo(buffer);
        }

        return state with
        {
            Offset = offset,
            ScanOffset = discard || position == length ? position : offset,
            DiscardingLine = discard,
            ParseGap = gap,
            SawLegacyUsage = legacy,
            SawUsage = usage,
            TurnId = turnId,
            Model = model,
            Effort = effort,
            AppliedSpeed = appliedSpeed,
            TurnSpeed = turnSpeed,
            Activity = activity?.State ?? state.Activity
        };
    }

    private static bool ReachedRecordLimit(List<CodexHistoryResponse> responses, CodexActivityLogReader? activity) =>
        responses.Count >= MaxResponses || activity?.Events.Count >= MaxActivityEvents;

    private static void ReadLine(ReadOnlyMemory<byte> line, Origin origin, ref bool gap, ref bool legacy, ref bool usage,
        ref string? turnId, ref string? model, ref string? effort, ref string? appliedSpeed, ref string? turnSpeed,
        List<CodexHistoryResponse> responses, CodexActivityLogReader? activity, long offset,
        ActivityClassification? classification)
    {
        var usageRecord = IsHistoryRecord(line.Span[..Math.Min(line.Length, 200)]);
        var activityRecord = activity?.ShouldRead(line.Span[..Math.Min(line.Length, CodexActivityLogReader.PrefixLength)]) == true;
        if (!usageRecord && !activityRecord)
            return;

        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            var payload = Object(row, "payload");
            var type = String(row, "type");
            if (Time(row, "timestamp") is not { } at)
            {
                gap |= usageRecord;
                if (activityRecord) activity!.ParseGap = true;
                return;
            }
            if (at < origin.Metadata.CreatedAt)
                return;
            var owner = String(payload, "thread_id") ?? String(payload, "sender_thread_id");
            if (owner is not null && !SameId(owner, origin.Metadata.Id))
                return;

            var ownerless = owner is null && CanReadOwnerless(row, origin.OwnOrdinal, origin.AmbiguousOrigin);
            if (usageRecord && type == "token_usage_record")
            {
                if (owner is null)
                {
                    gap |= ownerless;
                    return;
                }
                if (ReadResponse(payload, at) is not { } response)
                {
                    gap = true;
                    return;
                }
                var matched = turnId is not null && turnId == Label(payload, "turn_id");
                var normalized = response with
                {
                    Model = response.Model ?? (matched ? model : null),
                    Effort = response.Effort ?? (matched ? effort : null),
                    Speed = ReadSpeed(payload) ?? (matched ? turnSpeed : null) ?? appliedSpeed
                };
                responses.Add(normalized);
                activity?.ReadVerifiedResponse(payload, normalized);
                usage = true;
            }
            else
            {
                if (usageRecord && (owner is not null || ownerless) && type == "turn_context")
                {
                    turnId = Label(payload, "turn_id");
                    model = Label(payload, "model");
                    effort = ReadEffort(payload);
                    turnSpeed = ReadSpeed(payload);
                    classification?.Observe(String(payload, "cwd"), at);
                }
                else if (usageRecord && type == "event_msg" && String(payload, "type") == "thread_settings_applied" && owner is not null)
                    appliedSpeed = ReadSpeed(Object(payload, "thread_settings"));
                else if (usageRecord && (owner is not null || ownerless) && type == "event_msg" &&
                    String(payload, "type") == "token_count" &&
                    Object(payload, "info").ValueKind == JsonValueKind.Object)
                {
                    legacy = true;
                }
                // Paginated children can lack a copied-history boundary. Their ownerless activity
                // can only be used after the same thread produces an owned response for that exact turn.
                if (activityRecord && (owner is not null || ownerless || origin.OwnOrdinal is null))
                    activity!.Read(origin.Metadata.Id, type, payload, at, offset,
                        explicitOwner: owner is not null, needsOwnedTurn: owner is null && !ownerless);
            }
        }
        catch (JsonException)
        {
            gap |= usageRecord;
            if (activityRecord) activity!.ParseGap = true;
        }
    }

    private static bool IsHistoryRecord(ReadOnlySpan<byte> prefix) =>
        prefix.IndexOf("\"turn_context\""u8) >= 0 || prefix.IndexOf("\"token_usage_record\""u8) >= 0 ||
        prefix.IndexOf("\"token_count\""u8) >= 0 || prefix.IndexOf("\"thread_settings_applied\""u8) >= 0;

    private static string? ReadSpeed(JsonElement payload) =>
        (String(payload, "service_tier_for_turn") ?? String(payload, "service_tier")) switch
        {
            "default" or "standard" => "standard",
            "priority" or "fast" => "fast",
            "ultrafast" => "ultrafast",
            "flex" => "flex",
            null or "" => null,
            _ => "unsupported"
        };

    private static Origin? ReadMetadata(string path, ReadOnlyMemory<byte> line, ActivityClassification? classification)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (name.Length < 36 || !Guid.TryParseExact(name.AsSpan(name.Length - 36), "D", out var expected))
            return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            var payload = Object(row, "payload");
            if (String(row, "type") != "session_meta" || !Guid.TryParseExact(String(payload, "id"), "D", out var id) ||
                id != expected)
                return null;

            var source = Object(payload, "source");
            var isSubagent = source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _) ||
                String(payload, "source") == "subagent" || String(payload, "thread_source") == "subagent";
            var spawn = Object(Object(source, "subagent"), "thread_spawn");
            var fork = Object(source, "fork");
            var forkId = String(payload, "forked_from_id") ?? String(Object(payload, "attached_thread"), "parent_thread_id") ??
                String(fork, "parent_thread_id");
            var parentId = String(spawn, "parent_thread_id") ?? String(payload, "parent_thread_id") ?? forkId;
            var parent = Guid.TryParseExact(parentId, "D", out var parentGuid) && parentGuid != id
                ? parentGuid.ToString("D") : null;
            var relation = isSubagent ? "subagent" : forkId is not null || fork.ValueKind == JsonValueKind.Object ? "fork" :
                parentId is not null ? "unknown" :
                String(payload, "source") is "cli" or "vscode" or "exec" or "app_server" or "appServer" or "mcp" or "tui" ? "root" : "unknown";
            var ownOrdinal = Integer(payload, "subagent_history_start_ordinal") ??
                Integer(payload, "forked_from_ordinal_exclusive");
            var ambiguous = isSubagent || parentId is not null || relation == "fork";
            var cwd = String(payload, "cwd") is { Length: > 0 and <= 8192 } directory && !directory.Any(char.IsControl)
                ? directory : null;
            var role = Label(payload, "agent_role") ?? Label(spawn, "agent_role");
            string? activityOrigin = null;
            if (classification is not null)
            {
                classification.Initialize(cwd, payload);
                activityOrigin = isSubagent ? "Subagent" : String(payload, "source") switch
                {
                    "vscode" or "cli" when String(payload, "thread_source") == "user" => "Interaktiv",
                    "exec" => "Exec",
                    _ => "Okänd"
                };
            }
            return new(new(id.ToString("D"), parent, relation, cwd, role,
                Time(payload, "timestamp") ?? Time(row, "timestamp"), ActivityOrigin: activityOrigin), ownOrdinal, ambiguous);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class ActivityClassification(CodexActivityProjects mapper, string[]? known, DateTimeOffset? through)
    {
        private readonly HashSet<string> projects = new(known?.Take(2) ?? [], StringComparer.OrdinalIgnoreCase);
        private string initial = "Okänt projekt";

        internal string[] KnownProjects => projects.Order(StringComparer.Ordinal).ToArray();
        internal string Project => projects.Count > 1 ? "Flera BQ-projekt" : projects.SingleOrDefault() ?? initial;

        internal void Initialize(string? cwd, JsonElement payload)
        {
            initial = mapper.Location(Normalize(cwd));
            Add(cwd);
            if (!payload.TryGetProperty("runtime_workspace_roots", out var roots) || roots.ValueKind != JsonValueKind.Array)
                return;
            foreach (var root in roots.EnumerateArray().Take(32))
                if (root.ValueKind == JsonValueKind.String) Add(root.GetString());
        }

        internal void Observe(string? cwd, DateTimeOffset at)
        {
            if (through is null || at <= through) Add(cwd);
        }

        private void Add(string? path)
        {
            if (projects.Count < 2) mapper.AddProject(projects, Normalize(path));
        }

        private static string? Normalize(string? path) => path is { Length: > 0 and <= 8192 } && !path.Any(char.IsControl)
            ? CodexMonitorProjects.WorkingDirectory(path) : null;
    }

    private sealed record Origin(CodexHistoryMetadata Metadata, long? OwnOrdinal, bool AmbiguousOrigin);
}
