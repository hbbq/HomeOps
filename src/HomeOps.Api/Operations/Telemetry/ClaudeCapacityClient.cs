using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class ClaudeCapacityClient(IOptions<OperationsOptions> settings, TimeProvider clock) : IClaudeCapacityClient
{
    internal const string RequestId = "homeops-capacity";
    internal const string UsageRequest = """{"type":"control_request","request_id":"homeops-capacity","request":{"subtype":"get_usage","skip_behaviors":true}}""";
    private static readonly string[] UsageArguments =
        ["-p", "--await-claim", "--input-format", "stream-json", "--output-format", "stream-json",
         "--verbose", "--no-session-persistence"];
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    // Pass the user's native profile to the child without passing HomeOps secrets or alternate credentials.
    private static readonly HashSet<string> NativeEnvironment = new(StringComparer.OrdinalIgnoreCase)
    {
        "APPDATA", "CLAUDE_CONFIG_DIR", "COMSPEC", "HOME", "HOMEDRIVE", "HOMEPATH", "LANG", "LC_ALL",
        "LOCALAPPDATA", "PATH", "PATHEXT", "PROGRAMDATA", "PROGRAMFILES", "PROGRAMFILES(X86)",
        "SYSTEMDRIVE", "SYSTEMROOT", "TEMP", "TMP", "USERPROFILE", "WINDIR"
    };

    private static readonly (string Id, string Label)[] ModelWindows =
    [
        ("seven_day_opus", "Opus"),
        ("seven_day_sonnet", "Sonnet"),
        ("seven_day_fable", "Fable"),
        ("seven_day_haiku", "Haiku")
    ];

    internal static string? ModelScope(string? windowId) =>
        Array.Find(ModelWindows, window => window.Id == windowId).Label;

    private readonly ClaudeCapacityOptions _options = settings.Value.ClaudeCapacity;

    public async Task<ClaudeCapacitySample> ReadAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 120)));
        DirectoryInfo? directory = null;
        try
        {
            var executable = ResolveExecutable(_options.ExecutablePath);
            directory = Directory.CreateTempSubdirectory("homeops-claude-capacity-");
            var version = await ReadSmallTextAsync(executable, directory.FullName, ["--version"], deadline.Token);
            VerifyVersion(version, _options.ExpectedVersion);
            var auth = await ReadSmallTextAsync(executable, directory.FullName, ["auth", "status"], deadline.Token,
                exitReason: "authentication_error");
            VerifyAuthentication(auth, clock.GetUtcNow());

            var protocol = new UsageProtocol(clock);
            await ReadChildAsync(executable, directory.FullName, UsageArguments, protocol.Accept,
                UsageRequest, deadline.Token);
            return protocol.Complete();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClaudeCapacityException("timeout");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            throw new ClaudeCapacityException("process_unavailable");
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ResolveExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && !Path.IsPathFullyQualified(configured))
            throw new ClaudeCapacityException("invalid_executable_path", haltUntilRestart: true);

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = !string.IsNullOrWhiteSpace(configured) ? configured :
            string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, ".local", "bin", "claude.exe");
        if (path is null || !File.Exists(path))
            throw new ClaudeCapacityException("executable_unavailable");
        return path;
    }

    internal static void VerifyVersion(string version, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected) ||
            !string.Equals(version.Trim(), $"{expected} (Claude Code)", StringComparison.Ordinal))
            throw new ClaudeCapacityException("incompatible_version", haltUntilRestart: true);
    }

    internal static void VerifyAuthentication(string json, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (Property(root, "loggedIn").ValueKind != JsonValueKind.True ||
                Text(root, "apiProvider") != "firstParty" || Text(root, "authMethod") != "claude.ai" ||
                Text(root, "subscriptionType") != "team" || Timestamp(root, "loginExpiresAt") is { } expiresAt && expiresAt <= now)
                throw new ClaudeCapacityException("authentication_error");
        }
        catch (JsonException)
        {
            throw new ClaudeCapacityException("authentication_error");
        }
    }

    private static async Task<string> ReadSmallTextAsync(string executable, string directory, string[] arguments,
        CancellationToken token, string exitReason = "process_unavailable")
    {
        var output = new StringBuilder();
        await ReadChildAsync(executable, directory, arguments, text =>
        {
            output.AppendLine(text);
            return false;
        }, null, token, exitReason);
        if (output.Length == 0)
            throw new ClaudeCapacityException(exitReason);
        return output.ToString();
    }

    private static async Task ReadChildAsync(string executable, string directory, string[] arguments,
        Func<string, bool> accept, string? request, CancellationToken token, string exitReason = "no_meter_data")
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        VerifyNativeEnvironment(start.Environment.Keys);
        foreach (var name in start.Environment.Keys.Where(name => !NativeEnvironment.Contains(name)).ToArray())
            start.Environment.Remove(name);

        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new ClaudeCapacityException("process_unavailable");
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        var output = Task.CompletedTask;
        var stderr = Task.CompletedTask;
        try
        {
            if (request is not null)
            {
                await child.StandardInput.WriteLineAsync(request.AsMemory(), token);
                await child.StandardInput.FlushAsync(token);
            }
            else
            {
                child.StandardInput.Close();
            }

            output = ReadBoundedLinesAsync(child.StandardOutput, line =>
            {
                if (accept(line))
                    child.StandardInput.Close();
            }, reading.Token);
            stderr = ReadBoundedLinesAsync(child.StandardError, line =>
            {
                var reason = ClassifyDiagnostic(line);
                if (reason is not null)
                    throw new ClaudeCapacityException(reason, haltUntilRestart: reason == "policy_or_access_error");
            }, reading.Token);

            // Stop promptly if either stream detects an incompatible frame or a disallowed diagnostic.
            var first = await Task.WhenAny(output, stderr).WaitAsync(token);
            await first;
            await Task.WhenAll(output, stderr).WaitAsync(token);
            await child.WaitForExitAsync(token);
            if (child.ExitCode != 0)
                throw new ClaudeCapacityException(exitReason);
        }
        finally
        {
            reading.Cancel();
            if (!child.HasExited)
            {
                try
                {
                    child.Kill(entireProcessTree: true);
                    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await child.WaitForExitAsync(shutdown.Token);
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or OperationCanceledException)
                {
                    if (!child.HasExited)
                        throw new ClaudeCapacityException("child_cleanup_failed", haltUntilRestart: true);
                }
            }
            try { await Task.WhenAll(output, stderr).WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or ClaudeCapacityException or OperationCanceledException or TimeoutException) { }
        }
    }

    internal static void VerifyNativeEnvironment(IEnumerable<string> names)
    {
        // The verified path uses native first-party routing. Decline an override instead of silently removing it.
        if (names.Any(name => name.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ALL_PROXY", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ClaudeCapacityException("native_environment_override", haltUntilRestart: true);
        }
    }

    internal static async Task ReadBoundedLinesAsync(TextReader reader, Action<string> accept, CancellationToken token)
    {
        const int maxLine = 32 * 1024;
        const int maxTotal = 96 * 1024;
        const int maxLines = 48;
        var buffer = new char[1024];
        var line = new StringBuilder();
        var total = 0;
        var lines = 0;
        while (await reader.ReadAsync(buffer.AsMemory(), token) is var count && count > 0)
        {
            total += count;
            if (total > maxTotal)
                throw new ClaudeCapacityException("protocol_output_limit", haltUntilRestart: true);
            for (var index = 0; index < count; index++)
            {
                if (buffer[index] == '\n')
                {
                    AcceptLine();
                    continue;
                }
                if (line.Length >= maxLine)
                    throw new ClaudeCapacityException("protocol_output_limit", haltUntilRestart: true);
                line.Append(buffer[index]);
            }
        }
        if (line.Length > 0)
            AcceptLine();

        void AcceptLine()
        {
            if (++lines > maxLines)
                throw new ClaudeCapacityException("protocol_output_limit", haltUntilRestart: true);
            var value = line.ToString().TrimEnd('\r');
            if (value.Length > 0)
                accept(value);
            line.Clear();
        }
    }

    internal sealed class UsageProtocol(TimeProvider clock)
    {
        private bool _answered;
        private ClaudeCapacitySample? _sample;

        internal bool Accept(string line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var type = Text(root, "type");
                if (type == "system" && Text(root, "subtype") == "ui_invalidate")
                    return false;
                if (type is "assistant" or "user" or "stream_event" or "result")
                    throw new ClaudeCapacityException("possible_model_activity", haltUntilRestart: true);
                var response = Property(root, "response");
                if (type != "control_response" || Text(response, "request_id") != RequestId || _answered)
                    throw new ClaudeCapacityException("unexpected_protocol", haltUntilRestart: true);

                _answered = true;
                if (Text(response, "subtype") == "error")
                {
                    var failure = ClassifyDiagnostic(Text(response, "error"));
                    throw new ClaudeCapacityException(failure ?? "unexpected_protocol",
                        haltUntilRestart: failure is null or "policy_or_access_error");
                }
                var payload = Property(response, "response");
                if (Text(response, "subtype") != "success" || payload.ValueKind != JsonValueKind.Object)
                    throw new ClaudeCapacityException("unexpected_protocol", haltUntilRestart: true);
                _sample = Project(payload, clock.GetUtcNow());
                return true;
            }
            catch (JsonException)
            {
                throw new ClaudeCapacityException("unexpected_protocol", haltUntilRestart: true);
            }
        }

        internal ClaudeCapacitySample Complete() => _sample ?? throw new ClaudeCapacityException("no_meter_data");
    }

    internal static ClaudeCapacitySample Project(JsonElement payload, DateTimeOffset now)
    {
        if (Property(payload, "behaviors").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ClaudeCapacityException("unexpected_behavior_data", haltUntilRestart: true);
        var session = Property(payload, "session");
        if (Number(session, "total_cost_usd") > 0 || Number(session, "total_api_duration_ms") > 0 ||
            HasValues(Property(session, "model_usage")) || HasValues(Property(session, "modelUsage")))
            throw new ClaudeCapacityException("possible_model_activity", haltUntilRestart: true);

        var usage = Property(payload, "rate_limits");
        if (Property(payload, "rate_limits_available").ValueKind != JsonValueKind.True || usage.ValueKind != JsonValueKind.Object)
            throw new ClaudeCapacityException("no_meter_data");
        // Under the verified native contract the array is absent on a cached or ambiguous reply, even when the live array is empty.
        var scoped = Property(usage, "model_scoped");
        if (scoped.ValueKind != JsonValueKind.Array)
            throw new ClaudeCapacityException("freshness_unconfirmed");

        var windows = new List<ClaudeCapacityWindow>
        {
            ReadWindow(Property(usage, "five_hour"), "five_hour", "Five hours", 300, now),
            ReadWindow(Property(usage, "seven_day"), "seven_day", "Seven days", 10080, now)
        };
        foreach (var (id, label) in ModelWindows)
        {
            var reported = scoped.EnumerateArray().FirstOrDefault(item =>
                string.Equals(Text(item, "display_name"), label, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Text(item, "display_name"), "Claude " + label, StringComparison.OrdinalIgnoreCase));
            var meter = reported.ValueKind == JsonValueKind.Object ? reported : Property(usage, id);
            if (meter.ValueKind == JsonValueKind.Object)
                windows.Add(ReadWindow(meter, id, label, 10080, now));
        }
        var apps = Property(usage, "seven_day_oauth_apps");
        if (apps.ValueKind == JsonValueKind.Object)
            windows.Add(ReadWindow(apps, "seven_day_oauth_apps", "Claude integrated apps", 10080, now));

        var extra = Property(usage, "extra_usage");
        var currency = Text(extra, "currency");
        var extraUsage = extra.ValueKind == JsonValueKind.Object
            ? new ClaudeExtraUsage(Flag(extra, "is_enabled"), MinorUnits(extra, "used_credits"), MinorUnits(extra, "monthly_limit"),
                Nonnegative(Number(extra, "utilization")), currency is { Length: 3 } && currency.All(c => c is >= 'A' and <= 'Z') ? currency : null)
            : null;
        return new(now, windows, extraUsage);
    }

    private static ClaudeCapacityWindow ReadWindow(JsonElement meter, string id, string label, int minutes, DateTimeOffset now)
    {
        var amount = Number(meter, "utilization");
        var used = amount is >= 0 and <= 100 ? amount : null;
        var reset = Timestamp(meter, "resets_at");
        var status = reset is { } time && time <= now ? "expired" : used is null ? "unavailable" : reset is null ? "reported" : "active";
        return new(id, label, used, 100 - used, minutes, reset, status);
    }

    private static string? ClassifyDiagnostic(string? value)
    {
        if (value is null) return null;
        if (Regex.IsMatch(value, @"\b429\b|too many requests|throttl", RegexOptions.IgnoreCase)) return "throttled";
        if (Regex.IsMatch(value, @"\b401\b|login required|not logged in|expired", RegexOptions.IgnoreCase)) return "authentication_error";
        if (Regex.IsMatch(value, @"\b403\b|permission denied|managed settings|\bpolicy\b", RegexOptions.IgnoreCase)) return "policy_or_access_error";
        if (Regex.IsMatch(value, @"ECONNREFUSED|ENOTFOUND|ETIMEDOUT|EAI_AGAIN|failed to connect|CERT_", RegexOptions.IgnoreCase)) return "network_error";
        return null;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static decimal? Number(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } property && property.TryGetDecimal(out var number) ? number : null;

    private static decimal? Nonnegative(decimal? value) => value is >= 0 ? value : null;

    private static long? MinorUnits(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } property && property.TryGetInt64(out var amount) && amount >= 0 ? amount : null;

    private static bool? Flag(JsonElement value, string name) => Property(value, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static bool HasValues(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any();

    private static DateTimeOffset? Timestamp(JsonElement value, string name)
    {
        var property = Property(value, name);
        if (property.ValueKind != JsonValueKind.String || property.GetString() is not { Length: >= 20 } text ||
            !(text.EndsWith('Z') || text[^6] is '+' or '-') || !property.TryGetDateTimeOffset(out var stamp))
            return null;
        return stamp.ToUniversalTime();
    }
}
