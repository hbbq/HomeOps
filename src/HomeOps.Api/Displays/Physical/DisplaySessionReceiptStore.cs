using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal sealed record DisplaySessionReceipt(string SessionId, string LaunchId, string DocumentId, int Sequence)
{
    internal bool IsValid() =>
        SessionId is { Length: > 0 and <= 96 } &&
        SessionId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        RenderHeartbeat.IsId(LaunchId) && RenderHeartbeat.IsId(DocumentId) && Sequence > 0;
}

internal interface IDisplaySessionReceiptStore
{
    DisplaySessionReceipt? Load();
    void Save(DisplaySessionReceipt? receipt);
}

internal sealed class DisplaySessionReceiptStore(string stateDirectory, string scope, ILogger logger)
    : IDisplaySessionReceiptStore
{
    private const int Version = 1;
    private const int MaxBytes = 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private readonly string _scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    private readonly string _path = Path.Combine(stateDirectory, "cast-session.v1.json");

    public DisplaySessionReceipt? Load()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            var buffer = new byte[MaxBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var record = length <= MaxBytes ? JsonSerializer.Deserialize<StoredReceipt>(buffer.AsSpan(0, length), Json) : null;
            if (record is { Version: Version, Receipt: { } receipt } && record.Scope == _scope && receipt.IsValid())
                return receipt;

            logger.LogWarning("Physical display session receipt did not match the configured display or supported schema");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A new installation has no receipt.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Physical display session receipt could not be read ({FailureType})", error.GetType().Name);
        }

        return null;
    }

    public void Save(DisplaySessionReceipt? receipt)
    {
        string? pending = null;
        try
        {
            if (receipt is null)
            {
                if (Directory.Exists(stateDirectory))
                    File.Delete(_path);
                return;
            }

            Directory.CreateDirectory(stateDirectory);
            pending = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new StoredReceipt(Version, _scope, receipt), Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display session receipt could not be updated ({FailureType})", error.GetType().Name);
        }
        finally
        {
            if (pending is not null)
            {
                try { File.Delete(pending); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Physical display session temporary receipt could not be removed ({FailureType})",
                        error.GetType().Name);
                }
            }
        }
    }

    private sealed record StoredReceipt(int Version, string Scope, DisplaySessionReceipt Receipt);
}
