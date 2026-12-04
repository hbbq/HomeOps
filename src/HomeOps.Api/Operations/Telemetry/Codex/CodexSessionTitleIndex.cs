using System.Buffers;
using System.Text.Json;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexSessionTitleIndex
{
    private const int MaxReadBytes = 512 * 1024;
    private const int MaxLineBytes = 16 * 1024;
    private const int MaxNames = 4096;
    private const int MaxNameLength = 2048;

    private string? loadedPath;
    private (long Length, DateTime Write, DateTime Created) loadedFile;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, CodexValue<string>> Read(string home, IReadOnlySet<string> candidates,
        DateTimeOffset now, CancellationToken token)
    {
        var result = new Dictionary<string, CodexValue<string>>(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count == 0) return result;

        try
        {
            if (!CodexLocalPath.IsDirectory(home)) return result;
            var file = new FileInfo(Path.Combine(home, "session_index.jsonl"));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                entries.Clear();
                loadedPath = null;
                return result;
            }

            var identity = (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
            if (!string.Equals(loadedPath, file.FullName, StringComparison.Ordinal) || loadedFile != identity)
            {
                Load(file.FullName, token);
                loadedPath = file.FullName;
                loadedFile = identity;
            }

            foreach (var id in candidates)
            {
                if (entries.TryGetValue(id, out var entry) && entry.Name is { Length: > 0 } name)
                    result[id] = new(name, new("sessionIndex", now, entry.UpdatedAt, "fresh"));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            entries.Clear();
            loadedPath = null;
        }
        return result;
    }

    private void Load(string path, CancellationToken token)
    {
        entries.Clear();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = (int)Math.Min(stream.Length, MaxReadBytes);
        var start = stream.Length - length;
        stream.Position = start;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            // A writer may have replaced or shortened the index. Parse only the complete rows read.
            var bytes = rented.AsSpan(0, stream.ReadAtLeast(rented.AsSpan(0, length), length, throwOnEndOfStream: false));
            var cursor = bytes.LastIndexOf((byte)'\n');
            while (cursor >= 0 && entries.Count < MaxNames)
            {
                token.ThrowIfCancellationRequested();
                var previous = bytes[..cursor].LastIndexOf((byte)'\n');
                if (previous < 0 && start > 0) break;
                var line = bytes[(previous + 1)..cursor];
                if (line.Length is > 0 and <= MaxLineBytes)
                    Add(rented.AsMemory(previous + 1, line.Length));
                cursor = previous;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private void Add(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var idValue) ||
                idValue.ValueKind != JsonValueKind.String || idValue.GetString() is not { } id ||
                !Guid.TryParseExact(id, "D", out _) || entries.ContainsKey(id) ||
                !row.TryGetProperty("thread_name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                nameValue.GetString()?.Trim() is not { Length: <= MaxNameLength } name)
                return;

            var when = row.TryGetProperty("updated_at", out var updated) && updated.ValueKind == JsonValueKind.String &&
                updated.TryGetDateTimeOffset(out var at) ? at : (DateTimeOffset?)null;
            // Codex resolves by reverse file order. An empty update suppresses an older title.
            entries.Add(id, new(name, when));
        }
        catch (JsonException)
        {
        }
    }

    private sealed record Entry(string Name, DateTimeOffset? UpdatedAt);
}
