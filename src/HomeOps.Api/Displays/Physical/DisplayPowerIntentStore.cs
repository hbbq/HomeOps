using System.Text;

namespace HomeOps.Api.Displays.Physical;

internal interface IDisplayPowerIntentStore
{
    string Read();
    bool TrySave(string desired);
}

internal sealed class DisplayPowerIntentStore(string directory, ILogger logger) : IDisplayPowerIntentStore
{
    private readonly string _path = Path.Combine(directory, "power-intent");

    public string Read()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            if (stream.Length is < 2 or > 3)
                return "unknown";

            Span<byte> value = stackalloc byte[(int)stream.Length];
            stream.ReadExactly(value);
            return Encoding.ASCII.GetString(value) switch
            {
                "on" => "on",
                "off" => "off",
                _ => "unknown"
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return "on";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display power intent could not be read ({FailureType})", error.GetType().Name);
            return "unknown";
        }
    }

    public bool TrySave(string desired)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(desired is "on" or "off", true);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(desired));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display power intent could not be saved ({FailureType})", error.GetType().Name);
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
