using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal interface ICodexAppServer
{
    Task<JsonElement?> ReadRateLimitsAsync(CancellationToken cancellationToken);
    Task<JsonElement?> ReadAccountUsageAsync(CancellationToken cancellationToken);
}

internal sealed class CodexAppServerClient(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment) : ICodexAppServer
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<JsonElement?> ReadRateLimitsAsync(CancellationToken cancellationToken) =>
        ReadAsync("account/rateLimits/read", new { excludeResetCreditDetails = true }, cancellationToken);

    public Task<JsonElement?> ReadAccountUsageAsync(CancellationToken cancellationToken) =>
        ReadAsync("account/usage/read", new { }, cancellationToken);

    private async Task<JsonElement?> ReadAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var options = settings.Value.CodexCapacity;
        if (!options.UseAppServer)
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.RpcTimeoutSeconds, 2, 20)));
        var token = deadline.Token;
        try
        {
            await _gate.WaitAsync(token);
            try
            {
                return await ReadChildAsync(Executable(options.ExecutablePath), method, parameters, token);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Codex App Server did not complete a read.");
        }
    }

    private string Executable(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured, environment.ContentRootPath);
        }

        if (OperatingSystem.IsWindows())
        {
            // The desktop installation is a native executable. The PATH entry may be an NVM proxy.
            var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "OpenAI", "Codex", "bin", "codex.exe");
            if (File.Exists(desktop))
            {
                return desktop;
            }
        }

        return OperatingSystem.IsWindows() ? "codex.exe" : "codex";
    }

    private async Task<JsonElement> ReadChildAsync(string executable, string method, object parameters, CancellationToken token)
    {
        var userDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var start = new ProcessStartInfo(executable)
        {
            // Prefer a location outside the checked-out repos. No existing Codex daemon is contacted.
            WorkingDirectory = Directory.Exists(userDirectory) ? userDirectory : environment.ContentRootPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8
        };
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--listen");
        start.ArgumentList.Add("stdio://");
        start.Environment.Remove("OPENAI_API_KEY");
        start.Environment.Remove("CODEX_THREAD_ID");
        start.Environment.Remove("CODEX_API_KEY");
        start.Environment.Remove("OPENAI_ADMIN_KEY");
        start.Environment.Remove("WAKATIME_API_KEY");
        start.Environment.Remove("Operations__OpenAiUsage__AdminApiKey");
        start.Environment.Remove("Operations:OpenAiUsage:AdminApiKey");
        start.Environment.Remove("Operations__WakaTime__OAuthAccessToken");
        start.Environment.Remove("Operations:WakaTime:OAuthAccessToken");

        using var child = Process.Start(start) ?? throw new IOException("The private Codex App Server did not start.");
        var drainError = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            await WriteAsync(new
            {
                id = 1,
                method = "initialize",
                @params = new { clientInfo = new { name = "homeops-observer", version = "1.0.0" } }
            });
            _ = await ReadResultAsync(child.StandardOutput, 1, token);
            await WriteAsync(new { method = "initialized" });
            await WriteAsync(new { id = 2, method, @params = parameters });
            return await ReadResultAsync(child.StandardOutput, 2, token);
        }
        finally
        {
            child.StandardInput.Close();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await child.WaitForExitAsync(shutdown.Token);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                try
                {
                    // Only this invocation's private child is ever stopped or awaited.
                    child.Kill();
                    using var waitAfterKill = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await child.WaitForExitAsync(waitAfterKill.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (InvalidOperationException) when (child.HasExited)
                {
                }
            }
            try
            {
                await drainError.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or TimeoutException)
            {
                // Stderr may include diagnostic text. It is never logged or returned.
            }
        }

        async Task WriteAsync(object message)
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
            await child.StandardInput.FlushAsync(token);
        }
    }

    private static async Task<JsonElement> ReadResultAsync(StreamReader output, int id, CancellationToken token)
    {
        while (await output.ReadLineAsync(token) is { } line)
        {
            if (line.Length > 4 * 1024 * 1024)
            {
                throw new InvalidDataException("The Codex App Server reply exceeded the size limit.");
            }
            if (line.Length == 0 || line[0] != '{')
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("id", out var responseId) || responseId.ValueKind != JsonValueKind.Number ||
                    !responseId.TryGetInt32(out var number) || id != number)
                {
                    continue;
                }
                if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("The Codex App Server did not return the requested read result.");
                }
                return result.Clone();
            }
            catch (JsonException)
            {
                // The child can emit unrelated diagnostics before the JSON lines handshake.
            }
        }

        throw new IOException("The Codex App Server closed its reply stream.");
    }
}
