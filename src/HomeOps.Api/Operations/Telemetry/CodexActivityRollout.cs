using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class CodexActivityRolloutState
{
    public string? SessionHash { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? LastUsageAt { get; set; }
    public DateTimeOffset FileUpdatedAt { get; set; }
    public long Offset { get; set; }
    public long Ordinal { get; set; }
    public long ScannedLength { get; set; }
    public bool ReachedEnd { get; set; }
    public string PrefixHash { get; set; } = "";
    public string TailHash { get; set; } = "";
    public bool Forked { get; set; }
    public long? CopiedPrefix { get; set; }
    public string Origin { get; set; } = "Okänd";
    public string InitialLocation { get; set; } = "Okänt projekt";
    public HashSet<string> Projects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string Model { get; set; } = "Okänd modell";
    public string Effort { get; set; } = "Okänd";
    public CodexActivityTokenTotals? PreviousUsage { get; set; }
    public List<CodexActivityBucket> Buckets { get; set; } = [];

    public CodexActivityRolloutState Copy() => new()
    {
        SessionHash = SessionHash, CreatedAt = CreatedAt, LastUsageAt = LastUsageAt, FileUpdatedAt = FileUpdatedAt,
        Offset = Offset, Ordinal = Ordinal, ScannedLength = ScannedLength, ReachedEnd = ReachedEnd,
        PrefixHash = PrefixHash, TailHash = TailHash, Forked = Forked, CopiedPrefix = CopiedPrefix,
        Origin = Origin, InitialLocation = InitialLocation, Projects = new(Projects, StringComparer.OrdinalIgnoreCase),
        Model = Model, Effort = Effort, PreviousUsage = PreviousUsage, Buckets = [.. Buckets]
    };
}

internal sealed record CodexActivityScan(CodexActivityRolloutState State, long ScannedBytes, bool BudgetExhausted);

internal static class CodexActivityRollout
{
    private const int MarkerBytes = 128;
    private const int MaxLineBytes = 256 * 1024;
    private const long MaxCounter = 1_000_000_000_000;

    internal static async Task<CodexActivityScan> AdvanceAsync(string path, DateTimeOffset modified,
        CodexActivityRolloutState? previous, CodexActivityProjects projects, DateTimeOffset now, long budget,
        CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        var resume = previous is { Offset: > 0 } && length >= previous.Offset &&
            await SignatureAsync(stream, 0, (int)Math.Min(previous.Offset, MarkerBytes), token) == previous.PrefixHash &&
            await SignatureAsync(stream, Math.Max(0, previous.Offset - MarkerBytes), (int)Math.Min(previous.Offset, MarkerBytes), token) == previous.TailHash;
        var state = resume ? previous!.Copy() : new CodexActivityRolloutState();
        var cutoff = CodexActivityProjection.HistoryStart(now);
        state.Buckets.RemoveAll(bucket => bucket.Date < cutoff);
        var start = state.Offset;
        stream.Position = start;
        var buffer = new byte[64 * 1024];
        var pending = new ArrayBufferWriter<byte>();
        var copiedLineTooLarge = false;
        long bytes = 0;
        while (stream.Position < length && bytes < budget)
        {
            var limit = (int)Math.Min(Math.Min(buffer.Length, length - stream.Position), budget - bytes);
            var absolute = stream.Position;
            var read = await stream.ReadAsync(buffer.AsMemory(0, limit), token);
            if (read == 0) break;

            bytes += read;
            for (var index = 0; index < read;)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', index, read - index);
                var end = newline < 0 ? read : newline;
                var count = end - index;
                if (newline >= 0 && pending.WrittenCount == 0 && !copiedLineTooLarge)
                {
                    Consume(buffer.AsSpan(index, count), state, projects, now, cutoff);
                }
                else if (!copiedLineTooLarge)
                {
                    if (pending.WrittenCount + count <= MaxLineBytes)
                        pending.Write(buffer.AsSpan(index, count));
                    else
                        copiedLineTooLarge = true;
                }

                if (newline < 0) break;
                if (pending.WrittenCount > 0 && !copiedLineTooLarge)
                    Consume(pending.WrittenSpan, state, projects, now, cutoff);

                pending.Clear();
                copiedLineTooLarge = false;
                state.Ordinal++;
                state.Offset = absolute + newline + 1;
                index = newline + 1;
            }
        }

        state.ReachedEnd = stream.Position >= length;
        state.ScannedLength = length;
        state.FileUpdatedAt = modified;
        if (state.Offset > 0)
        {
            var markers = (int)Math.Min(state.Offset, MarkerBytes);
            state.PrefixHash = await SignatureAsync(stream, 0, markers, token);
            state.TailHash = await SignatureAsync(stream, state.Offset - markers, markers, token);
        }

        return new(state, bytes, !state.ReachedEnd);
    }

    private static async Task<string> SignatureAsync(FileStream stream, long start, int bytes, CancellationToken token)
    {
        var buffer = new byte[bytes];
        stream.Position = start;
        await stream.ReadExactlyAsync(buffer, token);
        return Convert.ToHexString(SHA256.HashData(buffer));
    }

    private static void Consume(ReadOnlySpan<byte> line, CodexActivityRolloutState state, CodexActivityProjects projects,
        DateTimeOffset now, DateOnly cutoff)
    {
        // Rollout NDJSON puts the envelope and payload type before the record body. The bounded
        // prefilter avoids decoding prompts and output. Parsing below still requires typed fields.
        var prefix = line[..Math.Min(line.Length, 256)];
        if (prefix.IndexOf("\"session_meta\""u8) < 0 && prefix.IndexOf("\"turn_context\""u8) < 0 &&
            prefix.IndexOf("\"token_count\""u8) < 0) return;

        try
        {
            using var json = JsonDocument.Parse(line.ToArray());
            var root = json.RootElement;
            if (!Object(root, "payload", out var payload)) return;
            var type = String(root, "type");
            if (state.Ordinal == 0 && type == "session_meta")
            {
                ReadSession(payload, state, projects, now);
                return;
            }

            // Child rollouts can include parent metadata, contexts and cumulative usage rows.
            // No trustworthy ordinal means there is no safe way to separate inherited usage.
            if (state.SessionHash is null || (state.Forked && (state.CopiedPrefix is null || state.Ordinal <= state.CopiedPrefix)))
                return;

            if (type == "turn_context")
            {
                state.Model = ReadModel(String(payload, "model"));
                state.Effort = ReadEffort(String(payload, "effort"));
                projects.AddProject(state.Projects, String(payload, "cwd"));
            }
            else if (type == "event_msg" && String(payload, "type") == "token_count" &&
                Object(payload, "info", out var info) && ReadStamp(root, "timestamp") is { } at &&
                at <= now.AddMinutes(1) && at >= state.CreatedAt)
            {
                ReadUsage(info, state, at, cutoff);
            }
        }
        catch (JsonException)
        {
            // Ignore an invalid complete row. Partial rows are replayed when their newline arrives.
        }
    }

    private static void ReadSession(JsonElement payload, CodexActivityRolloutState state, CodexActivityProjects projects, DateTimeOffset now)
    {
        if (!Guid.TryParse(String(payload, "id"), out var id) ||
            ReadStamp(payload, "timestamp") is not { } created || created > now.AddMinutes(1))
            return;

        state.SessionHash = CodexActivitySource.Digest(id.ToString("D"));
        state.CreatedAt = created;
        if (!payload.TryGetProperty("source", out var source))
            source = default;

        var subtype = source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _);
        var role = String(payload, "thread_source");
        state.Forked = subtype || role == "subagent" || Guid.TryParse(String(payload, "parent_thread_id"), out _) ||
            Guid.TryParse(String(payload, "forked_from_id"), out _);
        if (payload.TryGetProperty("subagent_history_start_ordinal", out var ordinal) && ordinal.ValueKind == JsonValueKind.Number &&
            ordinal.TryGetInt64(out var copied) && copied >= 0)
            state.CopiedPrefix = copied;

        state.Origin = subtype || role == "subagent" ? "Subagent" : source.ValueKind == JsonValueKind.String
            ? source.GetString() switch
            {
                "vscode" or "cli" when role == "user" => "Interaktiv",
                "exec" => "Exec",
                _ => "Okänd"
            }
            : "Okänd";
        var cwd = String(payload, "cwd");
        state.InitialLocation = projects.Location(cwd);
        projects.AddProject(state.Projects, cwd);
        if (payload.TryGetProperty("runtime_workspace_roots", out var roots) && roots.ValueKind == JsonValueKind.Array)
            foreach (var root in roots.EnumerateArray().Take(32))
                if (root.ValueKind == JsonValueKind.String) projects.AddProject(state.Projects, root.GetString());
    }

    private static void ReadUsage(JsonElement info, CodexActivityRolloutState state, DateTimeOffset at, DateOnly cutoff)
    {
        if (!Object(info, "total_token_usage", out var usage) || ReadTotals(usage) is not { } total)
            return;

        CodexActivityTokenTotals delta;
        if (state.PreviousUsage is { } baseline)
        {
            if (total.TotalTokens <= baseline.TotalTokens) return;

            delta = new(total.InputTokens - baseline.InputTokens, total.OutputTokens - baseline.OutputTokens,
                total.CachedInputTokens - baseline.CachedInputTokens, total.ReasoningOutputTokens - baseline.ReasoningOutputTokens);
            if (!Valid(delta)) return;
        }
        else
        {
            // Charge the first cumulative sample only when the per-call sample corroborates
            // it. On a resumed/incomplete rollout, imported prior usage is otherwise a baseline.
            delta = Object(info, "last_token_usage", out var last) && ReadTotals(last) == total
                ? total : CodexActivityTokenTotals.Zero;
        }

        state.PreviousUsage = total;
        if (delta.TotalTokens == 0) return;
        var local = TimeZoneInfo.ConvertTime(at, CodexActivityProjection.Stockholm);
        var date = DateOnly.FromDateTime(local.DateTime);
        if (date < cutoff) return;
        var index = state.Buckets.FindIndex(bucket => bucket.Date == date && bucket.Hour == local.Hour &&
            bucket.Model == state.Model && bucket.Reasoning == state.Effort);
        if (index >= 0)
        {
            var bucket = state.Buckets[index];
            state.Buckets[index] = bucket with { Tokens = bucket.Tokens + delta };
        }
        else
        {
            state.Buckets.Add(new(date, local.Hour, state.Model, state.Effort, delta));
        }
        if (state.LastUsageAt is null || at > state.LastUsageAt) state.LastUsageAt = at;
    }

    private static CodexActivityTokenTotals? ReadTotals(JsonElement source)
    {
        if (Count(source, "input_tokens") is not { } input || Count(source, "output_tokens") is not { } output ||
            Count(source, "cached_input_tokens") is not { } cached ||
            Count(source, "reasoning_output_tokens") is not { } reasoning ||
            Count(source, "total_tokens") is not { } total || input + output != total)
            return null;
        var counters = new CodexActivityTokenTotals(input, output, cached, reasoning);
        return Valid(counters) ? counters : null;
    }

    private static bool Valid(CodexActivityTokenTotals totals) =>
        totals.InputTokens >= 0 && totals.OutputTokens >= 0 &&
        totals.CachedInputTokens >= 0 && totals.CachedInputTokens <= totals.InputTokens &&
        totals.ReasoningOutputTokens >= 0 && totals.ReasoningOutputTokens <= totals.OutputTokens;

    private static long? Count(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) &&
        number is >= 0 and <= MaxCounter ? number : null;

    private static string? String(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? ReadStamp(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.TryGetDateTimeOffset(out var date) ? date : null;

    private static bool Object(JsonElement json, string name, out JsonElement value)
    {
        value = default;
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static string ReadEffort(string? effort) => effort switch
    {
        "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra" => effort,
        _ => "Okänd"
    };

    private static string ReadModel(string? value)
    {
        if (value is { Length: > 0 and <= 42 } && value.All(character =>
                char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '.' or '-') &&
            (value.StartsWith("gpt-", StringComparison.Ordinal) && value.Length > 4 && char.IsAsciiDigit(value[4]) ||
                value.StartsWith("codex-", StringComparison.Ordinal) ||
                value is "o1" or "o3" or "o4" || value.StartsWith("o4-", StringComparison.Ordinal)))
            return value;
        return "Okänd modell";
    }
}
