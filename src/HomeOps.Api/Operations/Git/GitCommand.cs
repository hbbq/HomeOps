using System.Diagnostics;
using System.Text;

namespace HomeOps.Api.Operations;

internal sealed class GitCommand(string executable, int timeoutSeconds)
{
    private const int MaxOutputChars = 4 * 1024 * 1024;
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30));
    private int commands;
    public int Commands => Volatile.Read(ref commands);

    public async Task<GitResult> RunAsync(string directory, CancellationToken stopping, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        // The service defines its own repository context, ignoring any caller's Git plumbing overrides.
        foreach (var key in info.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GCM_INTERACTIVE"] = "Never";
        info.Environment["LC_ALL"] = "C";
        foreach (var argument in new[]
        {
            "--no-optional-locks", "--no-pager", "--no-replace-objects", "-c", "core.fsmonitor=false",
            "-c", "core.untrackedCache=false", "-c", "diff.autoRefreshIndex=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null")
        }.Concat(arguments))
            info.ArgumentList.Add(argument);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        cancellation.CancelAfter(timeout);
        using var process = new Process { StartInfo = info };
        try
        {
            Interlocked.Increment(ref commands);
            if (!process.Start()) return new(null, "unavailable");
            var output = ReadBoundedAsync(process.StandardOutput, MaxOutputChars, cancellation);
            var error = ReadBoundedAsync(process.StandardError, 64 * 1024, cancellation);
            await Task.WhenAll(process.WaitForExitAsync(cancellation.Token), output, error);
            var stdout = await output;
            var stderr = await error;
            if (stdout is null || stderr is null) return new(null, "limited");
            if (process.ExitCode == 0) return new(stdout, null);
            return new(null, Error(stderr), process.ExitCode);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return new(null, "limited");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new(null, "unavailable");
        }
        finally
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // It may already have exited, or failed to start.
            }
        }
    }

    private static string Error(string stderr)
    {
        if (stderr.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
            stderr.Contains("access is denied", StringComparison.OrdinalIgnoreCase))
            return "permissionDenied";
        return "unavailable";
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader stream, int maximum, CancellationTokenSource stop)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), stop.Token)) > 0)
        {
            if (text.Length + read > maximum)
            {
                await stop.CancelAsync();
                return null;
            }
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }
}

internal sealed record GitResult(string? Output, string? Error, int? ExitCode = null);
