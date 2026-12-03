using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomeOps.Api.Operations;

internal sealed record BqRegisteredService(string Name, string Executable, Regex Match, Uri? ReadyUri,
    string? ReadyMethod, BqMcpReadiness? McpReadiness = null);
internal sealed record BqProcess(int Pid, int ParentPid, string Name, DateTimeOffset? Created,
    string? Executable, string? CommandLine);
internal sealed record BqRecordedProcess(int Pid, DateTimeOffset Created, string Executable, string CommandLine);
internal sealed record BqServiceRecord(BqRecordedProcess Root, BqRecordedProcess[] Children);
internal sealed record BqListener(int Pid, int Port, string Address);
internal sealed record BqInventory(BqProcess[]? Processes, BqListener[]? Listeners)
{
    internal static BqInventory Unavailable { get; } = new(null, null);
}
internal sealed record BqProcessEvidence(bool? Running, string Management, string? Issue,
    BqProcess? Root, HashSet<int> OwnedPids, int UnmanagedCount);

internal static partial class BqServiceEvidence
{
    private static readonly JsonSerializerOptions WindowsJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    // The same Windows inventory used by BQ. Only a child owned by this collector is launched.
    // Its raw command lines and stderr are never written to a log or Operations Center storage.
    private const string InventoryCommand = """
        $ErrorActionPreference='Stop'
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $processes=$null
        $listeners=$null
        try {
            $processes=@(Get-CimInstance Win32_Process -OperationTimeoutSec 7 -Property ProcessId,ParentProcessId,Name,CreationDate,ExecutablePath,CommandLine |
                Where-Object ProcessId -ne $PID |
                ForEach-Object {
                    [pscustomobject]@{
                        pid=$_.ProcessId; parentPid=$_.ParentProcessId; name=$_.Name
                        created=$(if($_.CreationDate){$_.CreationDate.ToUniversalTime().ToString('o')})
                        executable=$_.ExecutablePath; commandLine=$_.CommandLine
                    }
                })
        } catch {}
        try {
            $listeners=@(Get-NetTCPConnection -State Listen | ForEach-Object {
                [pscustomobject]@{ pid=$_.OwningProcess; port=$_.LocalPort; address=$_.LocalAddress }
            })
        } catch {}
        [pscustomobject]@{ processes=$processes; listeners=$listeners } | ConvertTo-Json -Depth 4 -Compress
        """;

    private static readonly string EncodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(InventoryCommand));

    internal static async Task<BqInventory> ReadInventoryAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return BqInventory.Unavailable;
        }

        var application = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(application)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", EncodedCommand })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return BqInventory.Unavailable;
            }
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(output, error, process.WaitForExitAsync(cancellationToken));
            return process.ExitCode == 0 && output.Result.Length <= 8 * 1024 * 1024
                ? JsonSerializer.Deserialize<BqInventory>(output.Result, WindowsJson) ?? BqInventory.Unavailable
                : BqInventory.Unavailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
            {
            }
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or Win32Exception or JsonException)
        {
            return BqInventory.Unavailable;
        }
    }

    internal static BqRegisteredService[] ReadRegistry(string path)
    {
        using var stream = OpenSmall(path);
        using var document = JsonDocument.Parse(stream);
        var registrations = OperationsJson.Required(document.RootElement, "services", JsonValueKind.Array);
        if (registrations.GetArrayLength() is < 1 or > 128)
        {
            throw new InvalidDataException("Invalid BQ service count.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        return registrations.EnumerateArray().Select(service =>
        {
            var name = OperationsJson.RequiredText(service, "name", 80);
            if (!NamePattern().IsMatch(name) || !names.Add(name))
            {
                throw new InvalidDataException("Invalid BQ service name.");
            }
            var executable = Path.GetFileName(OperationsJson.RequiredText(service, "executable", 512));
            var match = new Regex(OperationsJson.RequiredText(service, "match", 4096),
                RegexOptions.CultureInvariant, MatchTimeout);
            var method = OptionalText(service, "readyMethod");
            Uri? endpoint = null;
            BqMcpReadiness? mcp = null;
            if (OptionalText(service, "readyUrl") is { } address)
            {
                var port = OperationsJson.Required(service, "port", JsonValueKind.Number).GetInt32();
                if (LocalEndpoint(address) is { } candidate && candidate.Port == port)
                {
                    endpoint = candidate;
                }
                if (endpoint is not null && string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    mcp = BqMcpReadiness.FromRegistration(service);
                    if (mcp is null) method = "unsupported";
                }
                else if (endpoint is null || HasReadinessOptions(service) ||
                    method is null && HasValue(service, "readyMethod"))
                {
                    method = "unsupported";
                }
            }
            else if (HasValue(service, "readyUrl") || HasValue(service, "readyMethod") || HasReadinessOptions(service))
            {
                // A malformed endpoint or orphaned probe settings cannot prove a probe was intentionally omitted.
                method = "unsupported";
            }
            return new BqRegisteredService(name, executable, match, endpoint, method, mcp);
        }).ToArray();
    }

    internal static BqServiceRecord? ReadRecord(string path)
    {
        try
        {
            using var stream = OpenSmall(path);
            var record = JsonSerializer.Deserialize<BqServiceRecord>(stream, WindowsJson);
            if (record?.Root is null || !Valid(record.Root))
            {
                throw new InvalidDataException("Invalid BQ process identity.");
            }
            // BQ can record a child whose identity Windows would not disclose.
            // Only fully identified children can establish orphan evidence.
            return record with { Children = (record.Children ?? []).Where(Valid).ToArray() };
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        static bool Valid(BqRecordedProcess? process) => process is { Pid: > 0 } &&
            process.Created != default && !string.IsNullOrWhiteSpace(process.Executable) &&
            !string.IsNullOrWhiteSpace(process.CommandLine);
    }

    internal static BqProcessEvidence Inspect(BqRegisteredService service, BqServiceRecord? record, BqProcess[]? processes)
    {
        if (processes is null)
        {
            return Unknown("processVisibilityUnavailable");
        }

        var owned = new HashSet<int>();
        var root = record is null ? null : processes.FirstOrDefault(process => process.Pid == record.Root.Pid);
        var verified = root is not null && Same(record!.Root, root);
        string? issue = null;
        if (verified)
        {
            owned.Add(root!.Pid);
            do
            {
                var count = owned.Count;
                foreach (var process in processes)
                {
                    if (process.Created is not { } created || !owned.Contains(process.ParentPid) || Shared(process))
                    {
                        continue;
                    }
                    var parent = processes.First(item => item.Pid == process.ParentPid);
                    if (parent.Created <= created)
                    {
                        owned.Add(process.Pid);
                    }
                }
                if (owned.Count == count) break;
            } while (true);
        }
        else if (root is not null)
        {
            if (root.Created is null ||
                (root.Created == record!.Root.Created && !Identifiable(root)))
            {
                return Unknown("processVisibilityUnavailable");
            }
            issue = "identityChanged";
        }
        else if (record is not null)
        {
            foreach (var child in record.Children)
            {
                var runningChild = processes.FirstOrDefault(process => process.Pid == child.Pid);
                if (runningChild is not null && Same(child, runningChild) && !Shared(runningChild))
                {
                    owned.Add(child.Pid);
                }
            }
            if (owned.Count > 0)
            {
                issue = "parentExited";
            }
        }

        var matches = processes.Where(process => !owned.Contains(process.Pid) &&
            process.CommandLine is { Length: > 0 } command && service.Match.IsMatch(command)).ToArray();
        var candidates = matches.ToDictionary(process => process.Pid);
        var unmanagedCount = matches.Count(process => !candidates.TryGetValue(process.ParentPid, out var parent) ||
            parent.Created is null || process.Created is null || parent.Created > process.Created);
        if (owned.Count == 0 && unmanagedCount == 0 && issue is null &&
            processes.Any(process => !Identifiable(process) &&
                string.Equals(process.Name, service.Executable, StringComparison.OrdinalIgnoreCase)))
        {
            return Unknown("processVisibilityUnavailable");
        }

        var management = verified ? "managed" : owned.Count > 0 ? "orphaned" :
            unmanagedCount > 0 ? "unmanaged" : "none";
        return new(owned.Count > 0 || unmanagedCount > 0, management, issue, verified ? root : null, owned, unmanagedCount);
    }

    internal static BqProcessEvidence Unknown(string issue) => new(null, "unknown", issue, null, [], 0);

    internal static string ListenerEvidence(Uri endpoint, BqListener[]? listeners, HashSet<int> ownedPids)
    {
        if (listeners is null)
        {
            return "unknown";
        }
        var possible = listeners.Where(listener => listener.Port == endpoint.Port &&
            IPAddress.TryParse(listener.Address, out var bound) && CouldReceive(endpoint, bound)).ToArray();
        if (possible.Length == 0)
        {
            return "missing";
        }
        return possible.All(listener => ownedPids.Contains(listener.Pid)) ? "owned" : "foreign";
    }

    internal static Uri? LocalEndpoint(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 && (uri.Host == "localhost" ||
            IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip)) ? uri : null;

    private static bool CouldReceive(Uri endpoint, IPAddress bound)
    {
        if (bound.IsIPv4MappedToIPv6)
        {
            bound = bound.MapToIPv4();
        }
        if (endpoint.Host == "localhost")
        {
            return bound.Equals(IPAddress.Loopback) || bound.Equals(IPAddress.IPv6Loopback) ||
                bound.Equals(IPAddress.Any) || bound.Equals(IPAddress.IPv6Any);
        }

        var target = IPAddress.Parse(endpoint.DnsSafeHost);
        if (target.IsIPv4MappedToIPv6)
        {
            target = target.MapToIPv4();
        }
        return bound.Equals(target) || bound.Equals(IPAddress.IPv6Any) ||
            target.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && bound.Equals(IPAddress.Any);
    }

    private static bool Same(BqRecordedProcess record, BqProcess live) =>
        Identifiable(live) && record.Created == live.Created && record.Pid == live.Pid &&
        string.Equals(record.Executable, live.Executable, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(record.CommandLine, live.CommandLine, StringComparison.Ordinal);

    private static bool Identifiable(BqProcess process) => process.Created is not null &&
        !string.IsNullOrEmpty(process.Executable) && !string.IsNullOrEmpty(process.CommandLine);

    private static bool Shared(BqProcess process) =>
        process.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) ||
        process.Name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase) ||
        process.Name.Equals("VBCSCompiler.exe", StringComparison.OrdinalIgnoreCase) ||
        process.CommandLine is { } command && SharedCommandPattern().IsMatch(command);

    private static string? OptionalText(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasValue(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null;

    private static bool HasReadinessOptions(JsonElement service) =>
        HasValue(service, "readyBody") || HasValue(service, "readyHeaders") ||
        service.TryGetProperty("readyJsonRpc", out var rpc) && rpc.ValueKind is not (JsonValueKind.False or JsonValueKind.Null);

    private static FileStream OpenSmall(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length <= 1024 * 1024)
        {
            return stream;
        }

        stream.Dispose();
        throw new InvalidDataException("BQ metadata exceeds the size limit.");
    }

    [GeneratedRegex("^[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex("""(?i)(?:^|[/\\\s"'])VBCSCompiler\.dll(?:["']?\s|["']?$)|(?:^|\s)[/-]nodemode:\d+""",
        RegexOptions.CultureInvariant, 50)]
    private static partial Regex SharedCommandPattern();
}
