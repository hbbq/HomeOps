using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class BqServicesOptions : OperationsSourceOptions
{
    public string RegistryPath { get; set; } = "../../../bq.services.json";
    public string StateDirectory { get; set; } = "../../../.bq";
    public string HistoryPath { get; set; } = "App_Data/operations/bq-services-v1.json";
    public Dictionary<string, string> Expected { get; set; } = [];
    public bool ObserveOddmint { get; set; } = true;
    public string OddmintProcessDirectory { get; set; } = "../../../Oddmint";
}

internal sealed class BqServicesOperationsSource(
    IOptions<OperationsOptions> settings, IWebHostEnvironment environment,
    IHttpClientFactory clients, TimeProvider clock) : IOperationsSource
{
    private readonly BqServicesOptions options = settings.Value.BqServices;
    private readonly BqServiceTransitions transitions = new();
    private ResourceRootSample resourceRoots = new(null, []);

    public string Key => "services";
    public OperationsSourceOptions Options => options;

    internal (DateTimeOffset? ObservedAt, IReadOnlyList<WindowsServiceRoot> Roots) GetResourceRoots()
    {
        var sample = Volatile.Read(ref resourceRoots);
        return (sample.ObservedAt, sample.Roots);
    }

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(options.RegistryPath))
            {
                Volatile.Write(ref resourceRoots, new(null, []));
                return new(null, null, NotConfigured: true);
            }
            return await ReadSnapshotAsync(cancellationToken);
        }
        catch
        {
            Volatile.Write(ref resourceRoots, new(null, []));
            throw;
        }
    }

    private async Task<OperationsReading> ReadSnapshotAsync(CancellationToken cancellationToken)
    {
        var registryPath = Path.GetFullPath(options.RegistryPath, environment.ContentRootPath);
        var stateDirectory = Path.GetFullPath(options.StateDirectory, environment.ContentRootPath);
        var historyPath = string.IsNullOrWhiteSpace(options.HistoryPath)
            ? null : Path.GetFullPath(options.HistoryPath, environment.ContentRootPath);
        var registry = BqServiceEvidence.ReadRegistry(registryPath);
        var inventory = await BqServiceEvidence.ReadInventoryAsync(cancellationToken);
        var observed = clock.GetUtcNow();

        using var client = clients.CreateClient("OperationsBqReadiness");
        var work = registry.Select(async service =>
        {
            var record = ReadRecord(stateDirectory, service.Name);
            var configured = options.Expected.GetValueOrDefault(service.Name);
            var (expected, expectationSource) = Expectation(configured, record.Record is not null);
            var process = record.Issue is { } issue
                ? BqServiceEvidence.Unknown(issue)
                : BqServiceEvidence.Inspect(service, record.Record, inventory.Processes);
            var readiness = await ReadinessAsync(service, process, inventory.Listeners, client, cancellationToken);
            var started = process.Root?.Created;
            var processIssue = process.Issue ?? readiness.Issue ??
                (expected == "running" && process.Running == false ? "unexpectedStop" : null);

            return new ServiceObservation(new BqServiceStatus(service.Name, expected, expectationSource,
                process.Running, process.Management, readiness.Status, readiness.Ready, started,
                started is { } at && at <= observed ? (long)(observed - at).TotalSeconds : null,
                null, process.UnmanagedCount, processIssue), process.Root?.Pid);
        }).ToArray();
        var additional = registry.Any(service => service.Name == "oddmint")
            ? Task.FromResult(Array.Empty<BqExternalService>())
            : ObserveOddmintAsync(client, cancellationToken);
        var observations = await Task.WhenAll(work);
        var external = await additional;
        cancellationToken.ThrowIfCancellationRequested();

        var roots = observations
            .Where(item => item.RootPid is not null && item.Status.ProcessStartedAt <= observed)
            .Select(item => new WindowsServiceRoot(item.Status.Name, item.RootPid!.Value, item.Status.ProcessStartedAt!.Value))
            .ToList();
        if (external.Length == 1 &&
            BqServiceEvidence.LocalEndpoint(settings.Value.Oddmint.Url) is { } endpoint &&
            TryResolveOddmintRoot(endpoint, inventory, options.OddmintProcessDirectory, environment.ContentRootPath, observed) is { } root &&
            roots.All(existing => existing.Pid != root.Pid))
        {
            roots.Add(root);
            external[0] = external[0] with
            {
                ProcessStartedAt = root.StartedAt,
                UptimeSeconds = (long)(observed - root.StartedAt).TotalSeconds
            };
        }
        Volatile.Write(ref resourceRoots, new(inventory.Processes is null ? null : observed, roots.AsReadOnly()));

        transitions.Load(historyPath, observed);
        transitions.KeepServices(registry.Select(item => item.Name));
        var events = new List<OperationsEvent>();
        var rows = observations.Select(item => transitions.Observe(item.Status, item.RootPid, observed, events)).ToArray();
        transitions.Save(historyPath, observed);
        var data = new BqServicesData(rows, external, inventory.Processes is not null ? "available" : "unknown",
            inventory.Listeners is not null ? "available" : "unknown");
        // Durations advance without meaningfully changing the state of a service.
        var change = string.Join(';', rows.Select(item =>
            $"{item.Name}:{item.Expected}:{item.Running}:{item.Management}:{item.Readiness}:{item.ProcessStartedAt:o}:{item.Issue}"))
            + "|" + string.Join(';', external.Select(item => $"{item.Name}:{item.Status}"));
        return new(data, observed, change, Events: events);
    }

    internal static (string Expected, string Source) Expectation(string? configured, bool hasManagedRecord) =>
        configured?.ToLowerInvariant() switch
        {
            "running" => ("running", "configured"),
            "stopped" => ("stopped", "configured"),
            _ when hasManagedRecord => ("running", "managedRecord"),
            _ => ("unknown", "unknown")
        };

    private static (BqServiceRecord? Record, string? Issue) ReadRecord(string directory, string name)
    {
        try
        {
            return (BqServiceEvidence.ReadRecord(Path.Combine(directory, name + ".json")), null);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, "managedRecordUnavailable");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            return (null, "managedRecordUnavailable");
        }
    }

    internal static async Task<(string Status, bool? Ready, string? Issue)> ReadinessAsync(BqRegisteredService service,
        BqProcessEvidence process, BqListener[]? listeners, HttpClient client, CancellationToken cancellationToken)
    {
        if (service.ReadyUri is null && service.ReadyMethod is null)
        {
            return ("notApplicable", null, null);
        }
        if (process.Running == false)
        {
            return ("notRunning", false, null);
        }
        if (process.Running != true || process.OwnedPids.Count == 0)
        {
            return ("unknown", null, null);
        }
        var mcp = service.McpReadiness;
        var supportedMethod = mcp is not null
            ? string.Equals(service.ReadyMethod, "POST", StringComparison.OrdinalIgnoreCase)
            : service.ReadyMethod is null || service.ReadyMethod.Equals("GET", StringComparison.OrdinalIgnoreCase);
        if (service.ReadyUri is not { } endpoint || !supportedMethod)
        {
            return ("unknown", null, "readinessProbeUnsupported");
        }

        switch (BqServiceEvidence.ListenerEvidence(endpoint, listeners, process.OwnedPids))
        {
            case "unknown":
                return ("unknown", null, "readinessOwnershipUnknown");
            case "foreign":
                return ("unready", false, "readinessOwnershipMismatch");
            case "missing":
                return ("unready", false, "readinessListenerMissing");
        }

        var ok = await ProbeAsync(client, endpoint, mcp is null ? HttpMethod.Get : HttpMethod.Post, cancellationToken, mcp);
        return ok ? ("ready", true, null) : ("unready", false, "readinessProbeFailed");
    }

    private async Task<BqExternalService[]> ObserveOddmintAsync(HttpClient client, CancellationToken cancellationToken)
    {
        if (!options.ObserveOddmint || !settings.Value.Oddmint.Enabled ||
            string.IsNullOrWhiteSpace(settings.Value.Oddmint.Url))
        {
            return [];
        }
        if (BqServiceEvidence.LocalEndpoint(settings.Value.Oddmint.Url) is not { } endpoint)
        {
            return [new("Oddmint", "unknown")];
        }
        // Oddmint's Floor handler reads its in-memory presence without repeating the HQ database query.
        if (endpoint.Query.Equals("?handler=State", StringComparison.OrdinalIgnoreCase))
        {
            endpoint = new UriBuilder(endpoint) { Query = "handler=Floor" }.Uri;
        }
        var status = await ProbeAsync(client, endpoint, HttpMethod.Head, cancellationToken) ? "ready" : "offline";
        return [new("Oddmint", status)];
    }

    internal static WindowsServiceRoot? TryResolveOddmintRoot(Uri endpoint, BqInventory inventory,
        string? configuredDirectory, string contentRoot, DateTimeOffset observed)
    {
        if (string.IsNullOrWhiteSpace(configuredDirectory) ||
            inventory is not { Processes: { } processes, Listeners: { } listeners })
        {
            return null;
        }

        try
        {
            var directory = Path.GetFullPath(configuredDirectory, contentRoot);
            var candidates = processes.Where(process =>
                    process.Created is { } created && created <= observed &&
                    process.Executable is { } executable && Path.IsPathFullyQualified(executable) &&
                    string.Equals(Path.GetFileName(executable), "Oddmint.exe", StringComparison.OrdinalIgnoreCase))
                .Where(process =>
                {
                    var relative = Path.GetRelativePath(directory, process.Executable!);
                    return !Path.IsPathRooted(relative) && relative != ".." &&
                        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                        BqServiceEvidence.ListenerEvidence(endpoint, listeners, [process.Pid]) == "owned";
                }).Take(2).ToArray();
            return candidates.Length == 1
                ? new("oddmint", candidates[0].Pid, candidates[0].Created!.Value, "external") : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static async Task<bool> ProbeAsync(HttpClient client, Uri endpoint, HttpMethod method,
        CancellationToken cancellationToken, BqMcpReadiness? mcp = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = new HttpRequestMessage(method, endpoint);
            mcp?.SetRequest(request);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode && (mcp is null || await mcp.CheckResponseAsync(response.Content, timeout.Token));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or JsonException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed record ResourceRootSample(DateTimeOffset? ObservedAt, IReadOnlyList<WindowsServiceRoot> Roots);
    private sealed record ServiceObservation(BqServiceStatus Status, int? RootPid);
}

internal sealed record BqServicesData(BqServiceStatus[] Services, BqExternalService[] ExternalServices,
    string ProcessInventory, string ListenerInventory);
internal sealed record BqServiceStatus(string Name, string Expected, string ExpectationSource,
    bool? Running, string Management, string Readiness, bool? Ready, DateTimeOffset? ProcessStartedAt,
    long? UptimeSeconds, DateTimeOffset? LatestRestartAt, int UnmanagedCount, string? Issue);
internal sealed record BqExternalService(string Name, string Status, DateTimeOffset? ProcessStartedAt = null,
    long? UptimeSeconds = null);
