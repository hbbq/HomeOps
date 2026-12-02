using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal interface IPowerOffProvider
{
    Task<PowerProviderReply> CheckAuthenticationAsync(CancellationToken token);
    Task<PowerProviderReply> PowerOffAsync(Func<CancellationToken, Task<bool>> beforeSubmit, CancellationToken token);
}

internal sealed record PowerProviderReply(string Outcome, string Authentication, bool Submitted = false);

internal sealed class AssistantPowerOffProvider(
    string pythonPath, string receiverName, string language, ILogger logger) : IPowerOffProvider
{
    private static readonly string HelperPath = Path.Combine(AppContext.BaseDirectory, "PhysicalDisplayCast", "assistant_power.py");
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> HelperEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "SystemRoot", "SystemDrive", "WINDIR", "PATH", "TEMP", "TMP", "TMPDIR", "HOME",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "LANG"
    };
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 3
    };
    private const int MaxFrameBytes = 512;
    private static readonly TimeSpan AuthenticationTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(24);
    private static readonly TimeSpan PowerOffTimeout = TimeSpan.FromSeconds(35);

    private readonly SemaphoreSlim _commands = new(1, 1);
    private Child? _child;

    public Task<PowerProviderReply> CheckAuthenticationAsync(CancellationToken token) => RunAsync(null, token);

    public Task<PowerProviderReply> PowerOffAsync(Func<CancellationToken, Task<bool>> beforeSubmit, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(beforeSubmit);
        return RunAsync(beforeSubmit, token);
    }

    private async Task<PowerProviderReply> RunAsync(Func<CancellationToken, Task<bool>>? beforeSubmit, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new("cancelled", "unknown");
        if (!_commands.Wait(0))
            return new("helper-busy", "unknown");

        try
        {
            if (!await FinishChildAsync(force: true))
                return new("helper-cleanup-failed", "unknown");
            if (token.IsCancellationRequested)
                return new("cancelled", "unknown");

            _child = StartChild(beforeSubmit is null ? "check-auth" : "off");
            if (_child is not { Process: var process })
                return new("helper-unavailable", "unknown");

            var force = true;
            PowerProviderReply reply;
            bool childExited;
            try
            {
                reply = await ExchangeAsync(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, beforeSubmit, token);
                force = reply.Outcome is "helper-timeout" or "helper-protocol-error" or "cancelled";
            }
            finally
            {
                childExited = await FinishChildAsync(force);
            }
            return childExited ? reply : reply with { Outcome = "helper-cleanup-failed" };
        }
        finally
        {
            _commands.Release();
        }
    }

    private Child? StartChild(string action)
    {
        if (!Path.IsPathFullyQualified(pythonPath) || pythonPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            !File.Exists(pythonPath) || !File.Exists(HelperPath) ||
            string.IsNullOrWhiteSpace(receiverName) || receiverName.Length > 100 ||
            receiverName.StartsWith('-') || receiverName.Any(char.IsControl) ||
            language is not ("en-GB" or "en-US"))
            return null;

        var start = new ProcessStartInfo(pythonPath)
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
        foreach (var argument in new[] { "-I", "-u", HelperPath, action, "--receiver-name", receiverName, "--language", language })
            start.ArgumentList.Add(argument);
        foreach (var name in start.Environment.Keys.Where(key => !HelperEnvironment.Contains(key)).ToArray())
            start.Environment.Remove(name);

        try
        {
            if (Process.Start(start) is { } process)
                return new(process, process.StandardError.BaseStream.CopyToAsync(Stream.Null));
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display Assistant helper could not start ({FailureType})", error.GetType().Name);
        }

        return null;
    }

    internal static async Task<PowerProviderReply> ExchangeAsync(Stream input, Stream output,
        Func<CancellationToken, Task<bool>>? beforeSubmit, CancellationToken token)
    {
        var authentication = "unknown";
        var submitted = false;
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            phase.CancelAfter(AuthenticationTimeout);
            var readyOutcome = beforeSubmit is null ? "authenticated" : "ready";
            var initial = await WaitAsync(ReadReplyAsync(output, phase.Token), phase.Token);
            if (initial is not { Authentication: "ready" } || initial.Outcome != readyOutcome)
            {
                if (!IsPreparationFailure(initial))
                    throw new InvalidDataException("Unexpected Assistant helper authentication frame.");
                return new(initial.Outcome, initial.Authentication);
            }

            authentication = initial.Authentication;
            if (beforeSubmit is null)
                return new(initial.Outcome, authentication);

            phase.CancelAfter(GuardTimeout);
            if (!await WaitAsync(beforeSubmit(phase.Token), phase.Token))
                return new("guard-rejected", authentication);

            phase.Token.ThrowIfCancellationRequested();
            phase.CancelAfter(PowerOffTimeout);
            // Once the write begins, the helper may have accepted the command even if the pipe fails.
            submitted = true;
            var result = await WaitAsync(SubmitAsync(input, output, phase.Token), phase.Token);
            if (!IsPowerOffResult(result))
                throw new InvalidDataException("Unexpected Assistant helper command frame.");

            return new(result.Outcome, result.Authentication, Submitted: true);
        }
        catch (Exception error) when (error is OperationCanceledException or JsonException or InvalidDataException or IOException)
        {
            var outcome = error switch
            {
                OperationCanceledException when token.IsCancellationRequested => "cancelled",
                OperationCanceledException => "helper-timeout",
                JsonException or InvalidDataException => "helper-protocol-error",
                _ => "helper-exited"
            };
            return new(outcome, authentication, submitted);
        }
    }

    private static async Task<AssistantFrame> SubmitAsync(Stream input, Stream output, CancellationToken token)
    {
        await input.WriteAsync("off\n"u8.ToArray(), token);
        await input.FlushAsync(token);
        return await ReadReplyAsync(output, token);
    }

    private static async Task<T> WaitAsync<T>(Task<T> exchange, CancellationToken token)
    {
        try
        {
            return await exchange.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            // Windows anonymous pipe reads may finish only after the child has been terminated.
            _ = exchange.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<AssistantFrame> ReadReplyAsync(Stream output, CancellationToken token)
    {
        var buffer = new byte[MaxFrameBytes + 1];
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
                throw new InvalidDataException("Unsolicited Assistant helper output.");

            return JsonSerializer.Deserialize<AssistantFrame>(buffer.AsSpan(0, newline), Protocol)
                ?? throw new InvalidDataException("Missing Assistant helper response.");
        }

        throw new InvalidDataException("Assistant helper output exceeded the frame size limit.");
    }

    private static bool IsPreparationFailure(AssistantFrame frame) =>
        (frame.Outcome, frame.Authentication) is
            ("credential-missing", "missing") or
            ("credential-unreadable", "unreadable") or
            ("reauthorization-required", "reauthorization-required") or
            ("refresh-failed" or "timeout" or "dependency-error" or "credential-write-failed" or "invalid-request", "unavailable");

    private static bool IsPowerOffResult(AssistantFrame frame) =>
        (frame.Outcome, frame.Authentication) is
            ("request-completed" or "timeout" or "service-rejected" or "transport-unknown" or "cancelled", "ready") or
            ("reauthorization-required", "reauthorization-required");

    private async Task<bool> FinishChildAsync(bool force)
    {
        if (_child is not { } child)
            return true;

        var process = child.Process;
        try
        {
            if (!force && !process.HasExited)
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { }
                await WaitForExitAsync(process);
            }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await WaitForExitAsync(process);
            }

            if (!process.HasExited)
            {
                logger.LogWarning("Physical display Assistant helper did not exit after termination");
                return false;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            logger.LogWarning("Physical display Assistant helper cleanup failed ({FailureType})", error.GetType().Name);
            return false;
        }

        try { await child.Stderr.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or TimeoutException) { }
        process.Dispose();
        _child = null;
        return true;
    }

    private static async Task WaitForExitAsync(Process process)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }

    private sealed record AssistantFrame(string Outcome, string Authentication);
    private sealed record Child(Process Process, Task Stderr);
}
