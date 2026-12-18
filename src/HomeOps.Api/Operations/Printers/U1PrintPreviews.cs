using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed record U1PrintPreviewInfo(string Id, string Sha256, DateTimeOffset FinishedAt, int Width, int Height);

internal sealed class U1PrintPreviews
{
    internal const string Route = "/api/operations/snapmaker-u1/previews/v1";
    private const int MaxPreviews = 8;
    private const int MaxStoreBytes = 6 * 1024 * 1024;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private readonly string _file;
    private readonly TimeProvider _clock;
    private readonly ILogger<U1PrintPreviews> _log;
    private readonly Lock _gate = new();

    private sealed record Entry(string Id, DateTimeOffset FinishedAt, byte[] Png);

    public U1PrintPreviews(IHostEnvironment environment, TimeProvider clock, ILogger<U1PrintPreviews> log)
        : this(Path.Combine(environment.ContentRootPath, "App_Data", "operations"), clock, log) { }

    internal U1PrintPreviews(string directory, TimeProvider clock, ILogger<U1PrintPreviews> log)
    {
        _file = Path.Combine(directory, "snapmaker-print-previews-v1.json");
        _clock = clock;
        _log = log;
    }

    internal void Record(string id, DateTimeOffset finishedAt, byte[] png)
    {
        var entry = new Entry(id, finishedAt.ToUniversalTime(), png);
        if (!IsEligible(entry, _clock.GetUtcNow())) return;

        lock (_gate)
        {
            var temp = _file + ".tmp";
            try
            {
                var old = Read();
                if (old.Any(item => item.Id == id)) return;
                var next = old.Append(entry).OrderByDescending(item => item.FinishedAt).Take(MaxPreviews);
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                using (var stream = File.Create(temp))
                    JsonSerializer.Serialize(stream, next);
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception error) when (IsStorageError(error))
            {
                // Optional evidence must not interfere with printer telemetry or activity history.
                _log.LogWarning("Could not save a Snapmaker print preview ({FailureType}).", error.GetType().Name);
            }
        }
    }

    internal U1PrintPreviewInfo[] List()
    {
        lock (_gate)
        {
            return Read().Select(entry => new U1PrintPreviewInfo(
                entry.Id, Convert.ToHexStringLower(SHA256.HashData(entry.Png)), entry.FinishedAt,
                BinaryPrimitives.ReadInt32BigEndian(entry.Png.AsSpan(16)),
                BinaryPrimitives.ReadInt32BigEndian(entry.Png.AsSpan(20)))).ToArray();
        }
    }

    internal byte[]? Find(string id)
    {
        if (!ValidId(id)) return null;
        lock (_gate)
            return Read().FirstOrDefault(entry => entry.Id == id)?.Png;
    }

    private Entry[] Read()
    {
        try
        {
            using var stream = File.OpenRead(_file);
            if (stream.Length > MaxStoreBytes)
                throw new InvalidDataException("Snapmaker preview storage exceeds its limit.");
            var now = _clock.GetUtcNow();
            return (JsonSerializer.Deserialize<Entry?[]>(stream) ?? [])
                .OfType<Entry>().Where(entry => IsEligible(entry, now))
                .OrderByDescending(entry => entry.FinishedAt).DistinctBy(entry => entry.Id).Take(MaxPreviews).ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
    }

    private static bool IsEligible(Entry entry, DateTimeOffset now) =>
        ValidId(entry.Id) && entry.FinishedAt <= now && entry.FinishedAt >= now - Retention &&
        entry.Png is not null && BoundedPng.IsValid(entry.Png, staticOnly: true);

    private static bool ValidId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
}
