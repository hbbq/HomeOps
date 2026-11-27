using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class AgentControllerHistorySource(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment,
    TimeProvider timeProvider) : IOperationsSource
{
    private static readonly JsonSerializerOptions CheckpointJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly OperationsOptions options = settings.Value;
    private AgentHistoryCheckpoint? current;

    public string Key => "agentHistory";
    public OperationsSourceOptions Options => options.AgentHistory;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var configuration = options.AgentHistory;
        if (string.IsNullOrWhiteSpace(configuration.Path) || string.IsNullOrWhiteSpace(configuration.CheckpointPath))
        {
            return new(null, null);
        }

        var path = Path.GetFullPath(configuration.Path, environment.ContentRootPath);
        var checkpoint = Path.GetFullPath(configuration.CheckpointPath, environment.ContentRootPath);
        if (string.Equals(path, checkpoint, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidDataException("AgentController log and checkpoint must be separate files.");
        }

        current ??= await LoadAsync(checkpoint, path, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var next = current.Copy();
        var changed = await AgentHistoryLog.AdvanceAsync(path, next, now, cancellationToken);
        var pruned = next.Prune(now.AddDays(-30));
        if (changed || pruned)
        {
            await SaveAsync(checkpoint, next, cancellationToken);
            current = next;
        }

        var (active, idleConfirmed, workObservedAt) = FindActive(current, now);
        var projection = AgentHistoryProjection.Build(current, active, now);
        var data = projection.Data with { IdleConfirmed = idleConfirmed, WorkObservedAt = workObservedAt, ScannedAt = timeProvider.GetUtcNow() };
        return new(data, current.LatestAt, Events: projection.Events);
    }

    private (IReadOnlyList<AgentHistoryActive> Active, bool IdleConfirmed, DateTimeOffset? WorkObservedAt)
        FindActive(AgentHistoryCheckpoint state, DateTimeOffset now)
    {
        var runnerPath = options.AgentHistory.RunnerStatePath;
        if (string.IsNullOrWhiteSpace(runnerPath) || AgentControllerProcessEvidence.ChildStartTimes(
            Path.GetFullPath(runnerPath, environment.ContentRootPath)) is not { } childStarts)
        {
            return ([], false, null);
        }
        var open = AgentHistoryProjection.MatchActive(state.Runs.Values, childStarts, now);
        if (open.Count == 0)
        {
            return ([], childStarts.Count == 0, now);
        }

        var project = options.AgentController.Path;
        var active = open.Select(run => new AgentHistoryActive(run.Stage,
            open.Count == 1 && !string.IsNullOrWhiteSpace(project)
                ? AgentControllerProcessEvidence.ClaimedProject(
                    Path.GetFullPath(project, environment.ContentRootPath), run, now)
                : null,
            run.StartedAt!.Value, run.Id)).ToArray();
        return (active, false, now);
    }

    private static async Task<AgentHistoryCheckpoint> LoadAsync(string file, string source, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 65_536, FileOptions.Asynchronous);
            var checkpoint = await JsonSerializer.DeserializeAsync<AgentHistoryCheckpoint>(stream, CheckpointJson, token);
            if (checkpoint is { Version: 1 } && string.Equals(checkpoint.SourcePath, source, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return checkpoint;
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { }

        return new AgentHistoryCheckpoint { SourcePath = source };
    }

    private static async Task SaveAsync(string checkpoint, AgentHistoryCheckpoint state, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(checkpoint)!);
        var pending = checkpoint + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65_536, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, state, CheckpointJson, token);
                await stream.FlushAsync(token);
            }
            File.Move(pending, checkpoint, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}

internal sealed class AgentHistoryCheckpoint
{
    public int Version { get; init; } = 1;
    public string SourcePath { get; init; } = "";
    public AgentHistoryCursor? Cursor { get; set; }
    public DateTimeOffset? CoverageSince { get; set; }
    public DateTimeOffset? LatestAt { get; set; }
    public Dictionary<Guid, AgentHistoryRun> Runs { get; init; } = new();
    public Dictionary<Guid, DateTimeOffset> Skipped { get; init; } = new();

    public AgentHistoryCheckpoint Copy() => new()
    {
        SourcePath = SourcePath,
        Cursor = Cursor,
        CoverageSince = CoverageSince,
        LatestAt = LatestAt,
        Runs = new(Runs),
        Skipped = new(Skipped)
    };

    public bool Prune(DateTimeOffset since)
    {
        var expired = Runs.Where(pair => pair.Value.LastAt < since).Select(pair => pair.Key).ToArray();
        var expiredSkipped = Skipped.Where(pair => pair.Value < since).Select(pair => pair.Key).ToArray();
        foreach (var id in expired) Runs.Remove(id);
        foreach (var id in expiredSkipped) Skipped.Remove(id);
        return expired.Length + expiredSkipped.Length > 0;
    }
}

internal sealed record AgentHistoryCursor(long Offset, string Identity, byte[] Prefix, byte[] Tail);
internal sealed record AgentHistoryRun(Guid Id, string Stage, DateTimeOffset LastAt,
    DateTimeOffset? StartedAt = null, DateTimeOffset? StartObservedAt = null, int? TimeoutSeconds = null,
    AgentHistorySummary? Summary = null, AgentHistoryRepositoryResult[]? RepositoryResults = null);
internal sealed record AgentHistorySummary(DateTimeOffset At, DateTimeOffset ObservedAt, string Result,
    AgentHistoryItem[] Items, string[] Repositories, bool VerificationFailed);
internal sealed record AgentHistoryItem(string Repository, string Kind, int Number);
internal sealed record AgentHistoryRepositoryResult(string Repository, DateTimeOffset At, DateTimeOffset ObservedAt, string Outcome);

internal static class AgentHistoryLog
{
    private const int MarkerBytes = 256;
    private const int MaxLineBytes = 256 * 1024;
    private static readonly HashSet<string> Stages = ["ideate", "triage", "investigate", "implement", "review", "reject"];

    internal static async Task<bool> AdvanceAsync(string path, AgentHistoryCheckpoint state,
        DateTimeOffset now, CancellationToken token)
    {
        await using var stream = Open(path);
        var previous = state.Cursor;
        var identity = Identity(stream);
        var resume = previous is not null && identity == previous.Identity && await MatchesAsync(stream, previous, token);
        if (!resume && previous is { Offset: > 0 })
        {
            if (!await ReadRotatedAsync(path, previous, state, now, token))
            {
                // The new file has a gap of unknown size. Keep known work, but restart the
                // continuous coverage marker before making claims about complete periods.
                state.CoverageSince = null;
                state.LatestAt = null;
            }
        }

        var offset = resume ? previous!.Offset : 0;
        var end = await ReadAsync(stream, offset, state, now, token);
        if (resume && end == offset || (previous is null or { Offset: 0 }) && end == 0)
        {
            return false;
        }

        var markerSize = (int)Math.Min(end, MarkerBytes);
        state.Cursor = new AgentHistoryCursor(end, identity,
            await BytesAsync(stream, 0, markerSize, token),
            await BytesAsync(stream, end - markerSize, markerSize, token));
        return true;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 65_536, FileOptions.Asynchronous);

    private static async Task<bool> ReadRotatedAsync(string path, AgentHistoryCursor cursor,
        AgentHistoryCheckpoint state, DateTimeOffset now, CancellationToken token)
    {
        // Standard sibling archives can preserve complete lines that were written after the prior poll.
        // Ignore compressed/unrecognizable archives and accept that deleted archives cannot be recovered.
        var name = Path.GetFileName(path);
        var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, name + "*")
            .Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(File.GetLastWriteTimeUtc).ThenBy(file => file, StringComparer.Ordinal).TakeLast(12).ToArray();

        var matched = false;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var rotated = Open(candidate);
                if (matched)
                {
                    await ReadAsync(rotated, 0, state, now, token);
                }
                else if (await MatchesAsync(rotated, cursor, token))
                {
                    await ReadAsync(rotated, cursor.Offset, state, now, token);
                    matched = true;
                }
            }
            catch (FileNotFoundException) { }
        }
        return matched;
    }

    private static async Task<bool> MatchesAsync(FileStream stream, AgentHistoryCursor cursor, CancellationToken token)
    {
        if (cursor.Offset == 0 || stream.Length < cursor.Offset || cursor.Prefix.Length == 0)
        {
            return false;
        }

        var prefix = await BytesAsync(stream, 0, cursor.Prefix.Length, token);
        var tail = await BytesAsync(stream, cursor.Offset - cursor.Tail.Length, cursor.Tail.Length, token);
        return prefix.AsSpan().SequenceEqual(cursor.Prefix) && tail.AsSpan().SequenceEqual(cursor.Tail);
    }

    private static string Identity(FileStream stream)
    {
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(stream.SafeFileHandle, out var info))
        {
            return FormattableString.Invariant($"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}");
        }

        return File.GetCreationTimeUtc(stream.SafeFileHandle).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle info);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        private uint Attributes;
        private System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        private System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        private System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint Volume;
        private uint SizeHigh;
        private uint SizeLow;
        private uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    private static async Task<byte[]> BytesAsync(FileStream stream, long offset, int length, CancellationToken token)
    {
        stream.Position = offset;
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private static async Task<long> ReadAsync(FileStream stream, long offset, AgentHistoryCheckpoint state,
        DateTimeOffset now, CancellationToken token)
    {
        stream.Position = offset;
        var buffer = new byte[65_536];
        var fragments = new ArrayBufferWriter<byte>();
        var completeOffset = offset;
        var at = offset;
        var oversized = false;
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) > 0)
        {
            var position = 0;
            while (position < count)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', position, count - position);
                var length = (end < 0 ? count : end) - position;
                oversized |= fragments.WrittenCount + length > MaxLineBytes;
                if (!oversized)
                {
                    if (end >= 0 && fragments.WrittenCount == 0)
                    {
                        Consume(buffer.AsMemory(position, length), state, now);
                    }
                    else
                    {
                        fragments.Write(buffer.AsSpan(position, length));
                        if (end >= 0) Consume(fragments.WrittenMemory, state, now);
                    }
                }

                if (end < 0) break;
                completeOffset = at + end + 1;
                position = end + 1;
                fragments.Clear();
                oversized = false;
            }
            at += count;
        }

        return completeOffset;
    }

    private static void Consume(ReadOnlyMemory<byte> line, AgentHistoryCheckpoint state, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("run_id", out var identifier)
                || identifier.ValueKind != JsonValueKind.String || !identifier.TryGetGuid(out var id)
                || Text(root, "stage") is not { } stage || !Stages.Contains(stage)
                || !root.TryGetProperty("timestamp", out var time) || time.ValueKind != JsonValueKind.String
                || !time.TryGetDateTimeOffset(out var at) || at > now.AddMinutes(2))
            {
                return;
            }

            var eventName = Text(root, "event");
            if (eventName is not ("started" or "summary" or "repository_completed")) return;
            state.CoverageSince = state.CoverageSince is { } earliest && earliest < at ? earliest : at;
            state.LatestAt = state.LatestAt is { } latest && latest > at ? latest : at;
            if (at < now.AddDays(-30) || state.Skipped.ContainsKey(id)) return;

            var run = state.Runs.GetValueOrDefault(id) ?? new AgentHistoryRun(id, stage, at);
            if (run.Stage != stage) return;
            run = run with { LastAt = run.LastAt > at ? run.LastAt : at };
            switch (eventName)
            {
                case "started" when run.StartedAt is null || at < run.StartedAt:
                    var timeout = root.TryGetProperty("timeout_seconds", out var value)
                        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var seconds)
                        ? seconds : (int?)null;
                    state.Runs[id] = run with { StartedAt = at, StartObservedAt = now, TimeoutSeconds = timeout };
                    break;
                case "summary":
                    var result = Text(root, "result");
                    if (result == "skipped" && run.Summary is null && run.RepositoryResults is null)
                    {
                        state.Runs.Remove(id);
                        state.Skipped[id] = at;
                        break;
                    }
                    if (result is not ("success" or "error" or "skipped") || run.Summary is not null) break;
                    var byVerification = stage == "implement" && result == "error" &&
                        Text(root, "error_summary")?.StartsWith(
                            "ImplementationError: Implementation failed while running configured verification:", StringComparison.Ordinal) == true;
                    state.Runs[id] = run with { Summary = new(at, now, result,
                        Items(root).DistinctBy(item => (item.Repository.ToUpperInvariant(), item.Kind, item.Number)).ToArray(), JsonArray(root, "repositories")
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => ValidRepository(item.GetString())).OfType<string>()
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), byVerification) };
                    break;
                case "repository_completed" when stage == "ideate" && Text(root, "result") == "success":
                    var repository = ValidRepository(Text(root, "repository"));
                    var outcome = Text(root, "outcome");
                    var prior = run.RepositoryResults ?? [];
                    if (repository is not null && outcome is ("proposed_idea" or "no_idea")
                        && !prior.Any(item => string.Equals(item.Repository, repository, StringComparison.OrdinalIgnoreCase)))
                    {
                        state.Runs[id] = run with { RepositoryResults = [..prior, new(repository, at, now, outcome)] };
                    }
                    break;
            }
        }
        catch (JsonException)
        {
            // The producer is best effort. A malformed complete line cannot poison later known events.
        }
    }

    private static IEnumerable<AgentHistoryItem> Items(JsonElement root)
    {
        foreach (var item in JsonArray(root, "items"))
        {
            var repository = ValidRepository(Text(item, "repository"));
            var kind = Text(item, "kind");
            if (repository is not null && kind is ("issue" or "pull request")
                && item.TryGetProperty("number", out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var number) && number > 0)
            {
                yield return new(repository, kind, number);
            }
        }
    }

    private static IEnumerable<JsonElement> JsonArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static string? Text(JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static string? ValidRepository(string? value)
    {
        if (value is not { Length: > 2 and <= 200 }) return null;
        var pieces = value.Split('/');
        return pieces.Length == 2 && pieces.All(piece => piece.Length > 0 && piece.All(c =>
            char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ? value : null;
    }

    internal static string Project(string repository) => repository[(repository.IndexOf('/') + 1)..];
}
