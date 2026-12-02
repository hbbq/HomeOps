using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal interface IDisplayPresenceStore
{
    DisplayPresenceRecord? Load();
    bool TrySave(DisplayPresenceRecord state);
}

internal sealed record DisplayPresenceRecord(string Mode, bool Held, DateTimeOffset? LastMotionAt,
    DateTimeOffset? OffDeadline, int OffDelaySeconds, string? AutoDesired)
{
    internal bool IsValid()
    {
        if (DisplayPresenceOptions.NormalizeMode(Mode) != Mode ||
            OffDelaySeconds is < 1 or > 86_400 || AutoDesired is not (null or "on" or "off"))
        {
            return false;
        }

        if (LastMotionAt is not { } last)
            return OffDeadline is null && AutoDesired is null;

        return last >= DateTimeOffset.UnixEpoch && last < DateTimeOffset.MaxValue.AddDays(-1) &&
            OffDeadline == last.AddSeconds(OffDelaySeconds);
    }
}

internal sealed class DisplayPresenceStore(string stateDirectory, string scope, ILogger logger) : IDisplayPresenceStore
{
    private const int Version = 1;
    private const int MaxBytes = 2048;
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
    private readonly string _path = Path.Combine(stateDirectory, "presence.v1.json");

    public DisplayPresenceRecord? Load()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            var buffer = new byte[MaxBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var entry = length <= MaxBytes ? JsonSerializer.Deserialize<StoredState>(buffer.AsSpan(0, length), Json) : null;
            if (entry is { Version: Version, State: { } state } && entry.Scope == _scope && state.IsValid())
                return state;

            logger.LogWarning("Physical display presence state did not match the configured sensor or supported schema");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Physical display presence state could not be read ({FailureType})", error.GetType().Name);
        }

        return null;
    }

    public bool TrySave(DisplayPresenceRecord state)
    {
        if (!state.IsValid())
            return false;

        var pending = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(stateDirectory);
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new StoredState(Version, _scope, state), Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, _path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display presence state could not be saved ({FailureType})", error.GetType().Name);
            return false;
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record StoredState(int Version, string Scope, DisplayPresenceRecord State);
}
