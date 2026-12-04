using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexQuotaQueue : ICodexCapacityObserver
{
    private readonly Channel<CodexCapacitySample> pending = Channel.CreateBounded<CodexCapacitySample>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true
        });

    public void Observe(CodexCapacitySample sample) => pending.Writer.TryWrite(sample);

    internal List<CodexQuotaPoint> Drain()
    {
        var points = new List<CodexQuotaPoint>();
        while (pending.Reader.TryRead(out var sample))
            points.AddRange(CodexQuotaImporter.Project(sample));
        return points;
    }
}

internal sealed class CodexQuotaImporter(CodexQuotaStore store, CodexQuotaQueue queue,
    IOptions<OperationsOptions> operations, IHostEnvironment environment, TimeProvider clock,
    ILogger<CodexQuotaImporter> logger) : BackgroundService
{
    private const int MaxHomeOpsBytes = 4 * 1024 * 1024;
    private const int BatchBytes = 1024 * 1024;
    private const int MaxLineBytes = 256 * 1024;
    private const int MarkerBytes = 64;
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(2);

    internal static void AddCodexQuota(IServiceCollection services)
    {
        services.AddOptions<CodexQuotaOptions>().BindConfiguration(CodexQuotaOptions.Section);
        services.AddSingleton<CodexQuotaStore>();
        services.AddSingleton<CodexQuotaQueue>();
        services.AddSingleton<ICodexCapacityObserver>(service => service.GetRequiredService<CodexQuotaQueue>());
        services.AddHostedService<CodexQuotaImporter>();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = operations.Value.CodexCapacity;
        var homeCheck = DateTimeOffset.MinValue;
        var agentCheck = DateTimeOffset.MinValue;
        var retainAt = DateTimeOffset.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = clock.GetUtcNow();
                try
                {
                    if (now >= homeCheck)
                    {
                        homeCheck = now + Refresh;
                        ReadHomeOps(options.HistoryPath, now);
                    }
                    if (now >= agentCheck)
                    {
                        agentCheck = now + Refresh;
                        if (ReadAgent(options.FallbackPath, now, stoppingToken))
                            agentCheck = now.AddSeconds(1);
                    }

                    store.Record(queue.Drain(), now);
                    if (now >= retainAt)
                    {
                        retainAt = now.AddHours(1);
                        store.Retain(now);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or
                    InvalidOperationException or ArgumentException)
                {
                    logger.LogWarning("Codex Analytics could not persist quota observations ({FailureType})", exception.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(15), clock, stoppingToken);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static IEnumerable<CodexQuotaPoint> Project(CodexCapacitySample sample)
    {
        foreach (var window in sample.Windows)
            yield return new(sample.CapturedAt, sample.Source, sample.AccountScope ?? "localSignIn",
                window.Id, window.WindowMinutes, window.UsedPercent, window.ResetsAt, sample.Credits?.Balance,
                sample.Credits?.Unlimited, sample.ResetCreditsAvailable,
                window.WindowMinutes is null ? "unknown" : "provider",
                sample.Credits?.HasCredits, sample.OrdinaryUsageAllowed);
    }

    private void ReadHomeOps(string configured, DateTimeOffset now)
    {
        const string key = CodexQuotaStore.HomeOpsImport;
        try
        {
            using var stream = OpenHistory(configured, out var file);
            if (stream is null)
            {
                store.Import(key, [], null, "homeOpsHistoryMissing", now);
                return;
            }
            var saved = store.GetCheckpoint(key);
            var (size, written) = (stream.Length, file!.LastWriteTimeUtc.Ticks);
            if (saved?.FileSize == size && saved.WrittenTicks == written) return;
            if (size > MaxHomeOpsBytes)
            {
                store.Import(key, [], null, "homeOpsHistoryLimit", now);
                return;
            }
            store.Import(key, ReadLegacyPoints(stream), new(size, size, written, null, null), null, now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            store.Import(key, [], null, "homeOpsHistoryUnavailable", now);
        }
    }

    private bool ReadAgent(string configured, DateTimeOffset now, CancellationToken token)
    {
        const string key = CodexQuotaStore.AgentImport;
        try
        {
            using var stream = OpenHistory(configured, out var file);
            if (stream is null)
            {
                store.Import(key, [], null, "agentControllerHistoryMissing", now);
                return false;
            }
            var saved = store.GetCheckpoint(key);
            var written = file!.LastWriteTimeUtc.Ticks;
            if (saved is not null && saved.FileSize == stream.Length && saved.WrittenTicks == written && saved.Offset == stream.Length)
                return false;

            var batch = ReadAgentBatch(stream, saved, written, now, token);
            var reason = batch.Checkpoint.HadMalformedRows ? "agentControllerHistoryPartial" :
                batch.Checkpoint.Offset < batch.Checkpoint.FileSize ? "agentControllerHistoryPending" : null;
            store.Import(key, batch.Points, batch.Checkpoint, reason, now);
            return batch.HasMore;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            store.Import(key, [], null, "agentControllerHistoryUnavailable", now);
            return false;
        }
    }

    internal static CodexQuotaPoint[] ReadLegacyPoints(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var version = Property(root, "Version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            Property(root, "Points") is not { ValueKind: JsonValueKind.Array } points)
            throw new JsonException("Unsupported HomeOps quota history.");
        var result = new List<CodexQuotaPoint>();
        foreach (var row in points.EnumerateArray().Take(12_000))
        {
            var point = Property(row, "Point");
            var timestamp = Property(point, "Timestamp");
            var percent = Property(point, "UsedPercent");
            var window = Text(Property(point, "WindowId"));
            var source = Text(Property(row, "Source"));
            if (source is not ("appServer" or "agentController") || window is null || !BucketId(window) ||
                timestamp.ValueKind != JsonValueKind.String || !timestamp.TryGetDateTimeOffset(out var at) ||
                percent.ValueKind != JsonValueKind.Number || !percent.TryGetDecimal(out var used) || used is < 0 or > 1000)
                continue;
            var reset = Property(row, "ResetsAt");
            if (reset.ValueKind != JsonValueKind.String) reset = Property(point, "ResetsAt");
            var resetsAt = reset.ValueKind == JsonValueKind.String && reset.TryGetDateTimeOffset(out var time)
                ? time.ToUniversalTime() : (DateTimeOffset?)null;
            result.Add(new(at.ToUniversalTime(), source, CodexQuotaStore.LegacyScope, window, null, used, resetsAt,
                null, null, null, "unknown"));
        }
        return result.ToArray();
    }

    internal static CodexQuotaAgentBatch ReadAgentBatch(Stream stream, CodexQuotaImportCheckpoint? saved, long written,
        DateTimeOffset now, CancellationToken token)
    {
        var length = stream.Length;
        var valid = saved is not null && saved.Offset >= 0 && saved.Offset <= length &&
            saved.PrefixHash == Marker(stream, 0, (int)Math.Min(saved.Offset, MarkerBytes)) &&
            saved.AnchorHash == Marker(stream, Math.Max(0, saved.Offset - MarkerBytes), (int)Math.Min(saved.Offset, MarkerBytes));
        var offset = valid ? saved!.Offset : 0L;
        var skip = valid && saved!.SkipLine;
        var malformed = valid && saved!.HadMalformedRows;
        var points = new List<CodexQuotaPoint>();
        var buffer = new byte[(int)Math.Min(BatchBytes, length - offset)];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        var consumed = 0;
        token.ThrowIfCancellationRequested();
        while (consumed < buffer.Length)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', consumed);
            if (newline < 0)
            {
                if (buffer.Length - consumed >= MaxLineBytes || skip && buffer.Length == BatchBytes)
                {
                    skip = true;
                    malformed = true;
                    consumed = buffer.Length;
                }
                break;
            }
            if (!skip && newline - consumed <= MaxLineBytes)
            {
                try { points.AddRange(ReadAgentLine(buffer.AsMemory(consumed, newline - consumed), now)); }
                catch (JsonException) { malformed = true; }
            }
            else malformed = true;
            skip = false;
            consumed = newline + 1;
            token.ThrowIfCancellationRequested();
        }

        offset += consumed;
        var stored = new CodexQuotaImportCheckpoint(offset, length, written,
            Marker(stream, 0, (int)Math.Min(offset, MarkerBytes)),
            Marker(stream, Math.Max(0, offset - MarkerBytes), (int)Math.Min(offset, MarkerBytes)), skip, malformed);
        // The last incomplete line remains for the next append and never advances the checkpoint.
        return new(points.ToArray(), stored, buffer.Length == BatchBytes && consumed > 0);
    }

    private static IEnumerable<CodexQuotaPoint> ReadAgentLine(ReadOnlyMemory<byte> line, DateTimeOffset now)
    {
        if (line.Length == 0) yield break;
        if (line.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) line = line[3..];
        using var document = JsonDocument.Parse(line);
        foreach (var name in new[] { "before", "after" })
        {
            var reading = Property(document.RootElement, name);
            var captured = Property(reading, "capturedAt");
            if (captured.ValueKind != JsonValueKind.String || !captured.TryGetDateTimeOffset(out var at) ||
                at > now.AddMinutes(2) || at < now.AddMonths(-24)) continue;
            var sample = CodexCapacitySource.ParseSample(Property(reading, "snapshot"), at, "agentController");
            if (sample is null) continue;
            foreach (var point in Project(sample)) yield return point;
        }
    }

    private FileStream? OpenHistory(string configured, out FileInfo? info)
    {
        info = null;
        if (string.IsNullOrWhiteSpace(configured)) return null;
        var path = Path.GetFullPath(configured, environment.ContentRootPath);
        var containing = Path.GetDirectoryName(path);
        if (!File.Exists(path)) return null;
        if (containing is null || !CodexLocalPath.IsDirectory(containing) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("The quota history is unavailable.");
        info = new FileInfo(path);
        info.Refresh();
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static string? Marker(Stream stream, long offset, int count)
    {
        if (count == 0) return null;
        Span<byte> bytes = stackalloc byte[MarkerBytes];
        stream.Position = offset;
        stream.ReadExactly(bytes[..count]);
        return Convert.ToHexString(SHA256.HashData(bytes[..count]));
    }

    private static bool BucketId(string value)
    {
        var slash = value.IndexOf('/');
        return value.Length <= 128 && slash > 0 && slash < value.Length - 1 &&
            slash == value.LastIndexOf('/') && value.All(character => char.IsAsciiLetterOrDigit(character) ||
                character is '/' or '-' or '_' or '.');
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;
    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed record CodexQuotaAgentBatch(CodexQuotaPoint[] Points, CodexQuotaImportCheckpoint Checkpoint, bool HasMore);
