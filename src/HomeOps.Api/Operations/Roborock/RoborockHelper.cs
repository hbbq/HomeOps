using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Operations;

// Each pipe has one owner and one exchange at a time. Cloud downloads use a separate pipe.
internal sealed class RoborockHelper(string pythonPath, string helperPath) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };
    private static readonly HashSet<string> HelperEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "LOCALAPPDATA", "PATH", "SystemDrive", "SystemRoot", "TEMP", "TMP", "USERPROFILE", "WINDIR"
    };
    private Process? _process;
    private Task? _stderr;
    private bool _retiring;

    internal async Task<RoborockHelperReply> ExchangeAsync(
        string operation, string? reference, int maxBytes, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (_process is null || _retiring || _process.HasExited)
            {
                if (!await RetireAsync())
                    throw new IOException("Previous vacuum helper is still stopping.");
                Start();
            }

            var process = _process!;
            var request = JsonSerializer.SerializeToUtf8Bytes(new { operation, reference }, Protocol);
            var input = process.StandardInput.BaseStream;
            await input.WriteAsync(request, token);
            await input.WriteAsync("\n"u8.ToArray(), token);
            await input.FlushAsync(token);
            return await ReadReplyAsync(process.StandardOutput.BaseStream, maxBytes, token);
        }
        catch
        {
            await RetireAsync();
            throw;
        }
    }

    private void Start()
    {
        var start = new ProcessStartInfo(pythonPath)
        {
            WorkingDirectory = Path.GetDirectoryName(helperPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-I", "-B", "-u", helperPath })
            start.ArgumentList.Add(argument);
        foreach (var name in start.Environment.Keys.Where(key => !HelperEnvironment.Contains(key)).ToArray())
            start.Environment.Remove(name);

        _process = Process.Start(start) ?? throw new IOException("Could not start the vacuum helper.");
        _stderr = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _retiring = false;
    }

    internal static async Task<RoborockHelperReply> ReadReplyAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        var frame = new byte[maxBytes + 1];
        var used = 0;
        while (used < frame.Length)
        {
            var count = await stream.ReadAsync(frame.AsMemory(used), token);
            if (count == 0)
                throw new EndOfStreamException();
            var newline = Array.IndexOf(frame, (byte)'\n', used, count);
            used += count;
            if (newline < 0)
                continue;
            if (newline != used - 1)
                throw new InvalidDataException("Unsolicited vacuum helper output.");
            return JsonSerializer.Deserialize<RoborockHelperReply>(frame.AsSpan(0, newline), Protocol)
                ?? throw new InvalidDataException("Invalid vacuum helper reply.");
        }
        throw new InvalidDataException("Vacuum helper reply exceeded the frame size limit.");
    }

    private async Task<bool> RetireAsync()
    {
        if (_process is not { } process)
            return true;

        _retiring = true;
        try
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(500));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or TimeoutException)
        {
            return false;
        }

        if (_stderr is not null)
        {
            try { await _stderr.WaitAsync(TimeSpan.FromMilliseconds(250)); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
        }
        process.Dispose();
        _process = null;
        _stderr = null;
        return true;
    }

    public async ValueTask DisposeAsync() => await RetireAsync();
}

internal sealed record RoborockHelperReply(
    RoborockStatus? Status = null, string? Reference = null, string? MapPng = null,
    string? Error = null, int? RetryAfterSeconds = null, RoborockMapGeometry? MapGeometry = null,
    RoborockCleaningRecord? CleaningRecord = null);
