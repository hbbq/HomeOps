using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal interface IDisplayCastTransport : IAsyncDisposable
{
    int? HelperPid { get; }
    int HelperGeneration { get; }

    Task<CastReply> SendAsync(string operation, CancellationToken token, string? launchId = null, string? expectedSessionId = null);
}

internal sealed record CastReply(string Outcome, string State, string? AppId = null, string? SessionId = null)
{
    internal static CastReply Unknown(string outcome) => new(outcome, "unknown");
}

internal sealed class DisplayCastTransport(
    PhysicalDisplayControllerOptions options, PhysicalDisplayNetwork network, ILogger logger) : IDisplayCastTransport
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly string HelperPath = Path.Combine(AppContext.BaseDirectory, "PhysicalDisplayCast", "cast_helper.py");
    private static readonly HashSet<string> HelperEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "SystemDrive", "WINDIR", "PATH", "TEMP", "TMP", "TMPDIR", "HOME",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "LANG"
    };
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 5
    };
    private const int MaxReplyBytes = 2048;

    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private Child? _child;
    private bool _retiring;
    private int _helperPid;
    private int _helperGeneration;
    private int _requestId;

    public int? HelperPid => Volatile.Read(ref _helperPid) is var pid && pid > 0 ? pid : null;
    public int HelperGeneration => Volatile.Read(ref _helperGeneration);

    public async Task<CastReply> SendAsync(string operation, CancellationToken token,
        string? launchId = null, string? expectedSessionId = null)
    {
        var timeLimit = operation switch
        {
            "status" when launchId is null && expectedSessionId is null => TimeSpan.FromSeconds(20),
            "launch" when IsLaunchId(launchId) && expectedSessionId is null => TimeSpan.FromSeconds(40),
            "stop" when launchId is null && IsSessionId(expectedSessionId) => TimeSpan.FromSeconds(30),
            _ => throw new ArgumentException("Invalid display helper request.", nameof(operation))
        };

        using var active = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        await _commands.WaitAsync(active.Token);
        try
        {
            if (_child is not null && (_retiring || _child.Process.HasExited) && !await RetireChildAsync(graceful: false))
                return CastReply.Unknown("helper-cleanup-failed");

            active.Token.ThrowIfCancellationRequested();
            _child ??= StartChild();
            if (_child is null)
                return CastReply.Unknown("helper-unavailable");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(active.Token);
            timeout.CancelAfter(timeLimit);
            _requestId = _requestId == int.MaxValue ? 1 : _requestId + 1;
            var request = new CastRequest(_requestId, operation, launchId, expectedSessionId);
            var exchange = ExchangeAsync(_child.Process, request, timeout.Token);
            try
            {
                // A Windows anonymous pipe may remain blocked after its I/O token is cancelled.
                return await exchange.WaitAsync(timeout.Token);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
                InvalidOperationException or OperationCanceledException)
            {
                if (error is OperationCanceledException)
                {
                    _ = exchange.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                // A failed exchange can still have sent a Cast command. Never replay it here.
                var outcome = error switch
                {
                    OperationCanceledException => "helper-timeout",
                    InvalidDataException or JsonException => "helper-protocol-error",
                    _ => "helper-exited"
                };
                if (!await RetireChildAsync(graceful: false))
                    outcome = "helper-cleanup-failed";

                active.Token.ThrowIfCancellationRequested();
                logger.LogWarning("Physical display Cast helper exchange failed ({Outcome})", outcome);
                return CastReply.Unknown(outcome);
            }
        }
        finally
        {
            _commands.Release();
        }
    }

    private Child? StartChild()
    {
        if (!options.IsValid() || !File.Exists(options.PythonPath) || !File.Exists(HelperPath))
        {
            logger.LogWarning("Physical display Cast helper interpreter or script is unavailable");
            return null;
        }

        var start = new ProcessStartInfo(options.PythonPath!)
        {
            WorkingDirectory = Path.GetDirectoryName(HelperPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };

        foreach (var argument in new[] { "-I", "-u", HelperPath, "--receiver-address", network.ReceiverAddress.ToString(),
            "--receiver-id", options.ReceiverId!, "--receiver-name", options.ReceiverName!, "--gateway-origin", network.Origin })
        {
            start.ArgumentList.Add(argument);
        }
        foreach (var name in start.Environment.Keys.Where(key => !HelperEnvironment.Contains(key)).ToArray())
            start.Environment.Remove(name);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display Cast helper start failed ({FailureType})", error.GetType().Name);
            return null;
        }

        if (process is null)
            return null;

        // Drain the child's stderr without storing user paths, dependency diagnostics or raw Cast data.
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _requestId = 0;
        var pid = process.Id;
        Volatile.Write(ref _helperPid, pid);
        var generation = Interlocked.Increment(ref _helperGeneration);
        logger.LogInformation("Physical display Cast helper started (PID {HelperPid}, generation {Generation})", pid, generation);
        return new(process, stderr);
    }

    private static async Task<CastReply> ExchangeAsync(Process process, CastRequest request, CancellationToken token)
    {
        var frame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Protocol) + "\n");
        var input = process.StandardInput.BaseStream;
        await input.WriteAsync(frame, token);
        await input.FlushAsync(token);
        return await ReadReplyAsync(process.StandardOutput.BaseStream, request.Id, token);
    }

    internal static async Task<CastReply> ReadReplyAsync(Stream output, int id, CancellationToken token)
    {
        var buffer = new byte[MaxReplyBytes + 1];
        var used = 0;
        while (used < buffer.Length)
        {
            var count = await output.ReadAsync(buffer.AsMemory(used), token);
            if (count == 0)
                throw new EndOfStreamException();

            var newline = Array.IndexOf(buffer, (byte)'\n', used, count);
            used += count;
            if (newline < 0)
                continue;
            if (newline != used - 1)
                throw new InvalidDataException("Unsolicited display helper output.");

            var reply = JsonSerializer.Deserialize<CastResponse>(buffer.AsSpan(0, newline), Protocol);
            if (reply is null || reply.Id != id || !IsOutcome(reply.Outcome) ||
                reply.State is not ("idle" or "active" or "unknown") ||
                reply.AppId is not null && !IsSessionId(reply.AppId) ||
                reply.SessionId is not null && !IsSessionId(reply.SessionId) ||
                reply.State == "active" && (reply.AppId is null || reply.SessionId is null))
            {
                throw new InvalidDataException("Invalid display helper reply.");
            }
            return new(reply.Outcome, reply.State, reply.AppId, reply.SessionId);
        }

        throw new InvalidDataException("Display helper reply exceeded the frame size limit.");
    }

    private static bool IsOutcome(string? value) => value is "ok" or "busy" or "ambiguous" or "not-discovered" or
        "identity-mismatch" or "peer-mismatch" or "timeout" or "transport-error" or "invalid-request" or "dependency-error";

    private static bool IsLaunchId(string? value) =>
        value is { Length: 32 } && value.All(c => char.IsAsciiHexDigitLower(c));

    private static bool IsSessionId(string? value) =>
        value is { Length: > 0 and <= 96 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private async Task<bool> RetireChildAsync(bool graceful)
    {
        if (_child is not { } child)
            return true;

        // A replacement may send commands only after the previous child is known to have exited.
        _retiring = true;
        var process = child.Process;
        try
        {
            if (graceful && !process.HasExited)
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { }
                await WaitForExitAsync(process, TimeSpan.FromSeconds(2));
            }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await WaitForExitAsync(process, TimeSpan.FromSeconds(2));
            }
            if (!process.HasExited)
                return false;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            logger.LogWarning("Physical display Cast helper cleanup failed ({FailureType})", error.GetType().Name);
            return false;
        }

        try { await child.Stderr.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
        process.Dispose();
        _child = null;
        _retiring = false;
        Volatile.Write(ref _helperPid, 0);
        return true;
    }

    private static async Task WaitForExitAsync(Process process, TimeSpan limit)
    {
        using var wait = new CancellationTokenSource(limit);
        try { await process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        await _commands.WaitAsync();
        try
        {
            if (!await RetireChildAsync(graceful: true))
                logger.LogWarning("Physical display Cast helper did not exit after shutdown");
        }
        finally
        {
            _commands.Release();
        }
    }

    private sealed record Child(Process Process, Task Stderr);
    private sealed record CastRequest(int Id, string Operation, string? LaunchId, string? ExpectedSessionId);
    private sealed record CastResponse(int Id, string Outcome, string State, string? AppId = null, string? SessionId = null);
}
