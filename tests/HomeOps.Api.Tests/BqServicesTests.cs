using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class BqServicesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FirstStart = Now.AddDays(-1);
    private static readonly BqRegisteredService Service = new("homeops", "dotnet.exe", new Regex("HomeOps"),
        new Uri("http://localhost:54110/"), null);
    private static readonly BqRecordedProcess Root = new(120, FirstStart, @"C:\bin\dotnet.exe", "dotnet HomeOps");
    private static readonly BqProcess LiveRoot = new(Root.Pid, 15, "dotnet.exe", Root.Created, Root.Executable, Root.CommandLine);

    [Fact]
    public void RecordWithInaccessibleChildStillVerifiesItsRoot()
    {
        var path = Path.GetTempFileName();
        try
        {
            var inaccessible = new BqRecordedProcess(123, FirstStart, null!, null!);
            File.WriteAllText(path, JsonSerializer.Serialize(new BqServiceRecord(Root, [inaccessible])));
            var record = Assert.IsType<BqServiceRecord>(BqServiceEvidence.ReadRecord(path));
            Assert.Empty(record.Children);
            Assert.Equal("managed", BqServiceEvidence.Inspect(Service, record, [LiveRoot]).Management);
        }
        finally
        {
            File.Delete(path);
        }
    }


    [Fact]
    public void PidReuseCannotRetainManagedOwnershipEvenWithSameCommandLine()
    {
        var recycled = LiveRoot with { Created = Now.AddMinutes(-5) };
        var evidence = BqServiceEvidence.Inspect(Service, new(Root, []), [recycled]);

        Assert.True(evidence.Running);
        Assert.Equal("unmanaged", evidence.Management);
        Assert.Equal("identityChanged", evidence.Issue);
        Assert.Null(evidence.Root);
        Assert.Empty(evidence.OwnedPids);
    }

    [Fact]
    public void SamePidAndBirthWithDifferentCommandCannotRetainManagedOwnership()
    {
        var unrelated = LiveRoot with { CommandLine = "dotnet Unrelated" };
        var evidence = BqServiceEvidence.Inspect(Service, new(Root, []), [unrelated]);

        Assert.False(evidence.Running);
        Assert.Equal("none", evidence.Management);
        Assert.Equal("identityChanged", evidence.Issue);
    }

    [Fact]
    public void ProcessVisibilityFailureIsUnknownAndLeavesNoRoot()
    {
        var inaccessible = LiveRoot with { CommandLine = null };
        var record = new BqServiceRecord(Root, []);

        foreach (var evidence in new[]
        {
            BqServiceEvidence.Inspect(Service, record, null),
            BqServiceEvidence.Inspect(Service, record, [inaccessible]),
            BqServiceEvidence.Inspect(Service, null, [inaccessible])
        })
        {
            Assert.Null(evidence.Running);
            Assert.Equal("unknown", evidence.Management);
            Assert.Equal("processVisibilityUnavailable", evidence.Issue);
            Assert.Null(evidence.Root);
        }
    }

    [Fact]
    public void TreeRequiresParentBirthOrderAndExcludesSharedInfrastructure()
    {
        var evidence = BqServiceEvidence.Inspect(Service, new(Root, []),
        [
            LiveRoot,
            new(121, 120, "HomeOps.Api.exe", FirstStart.AddSeconds(1), @"C:\home\HomeOps.Api.exe", "HomeOps.Api"),
            new(122, 120, "w3.exe", FirstStart.AddSeconds(-5), @"C:\bin\w3.exe", "w3"),
            new(123, 120, "VBCSCompiler.exe", FirstStart.AddSeconds(2), @"C:\bin\VBCSCompiler.exe", "VBCSCompiler"),
            new(124, 121, "helper.exe", FirstStart.AddSeconds(3), @"C:\bin\helper.exe", "helper")
        ]);

        Assert.True(evidence.Running);
        Assert.Equal("managed", evidence.Management);
        Assert.Equal(new[] { 120, 121, 124 }, evidence.OwnedPids.Order());
    }

    [Fact]
    public void RecordedChildrenCanOutliveTheirRoot()
    {
        var survivor = new BqRecordedProcess(121, FirstStart.AddSeconds(1), @"C:\bin\child.exe", "child");
        var evidence = BqServiceEvidence.Inspect(Service, new(Root, [survivor]),
            [new(survivor.Pid, 120, "child.exe", survivor.Created, survivor.Executable, survivor.CommandLine)]);

        Assert.True(evidence.Running);
        Assert.Equal("orphaned", evidence.Management);
        Assert.Equal("parentExited", evidence.Issue);
        Assert.Null(evidence.Root);
    }

    [Theory]
    [InlineData("stopped", true, "stopped", "configured")]
    [InlineData("running", false, "running", "configured")]
    [InlineData(null, true, "running", "managedRecord")]
    [InlineData(null, false, "unknown", "unknown")]
    public void ExpectationIsIndependentOfCurrentProcess(string? desired, bool record, string expected, string source)
    {
        Assert.Equal((expected, source), BqServicesOperationsSource.Expectation(desired, record));
    }

    [Fact]
    public async Task ReadinessRequiresRelatedListenerAndSuccessfulHttpResponse()
    {
        var evidence = BqServiceEvidence.Inspect(Service, new(Root, []), [LiveRoot]);
        var http = new ProbeHandler(HttpStatusCode.ServiceUnavailable);
        using var client = new HttpClient(http);
        var failed = await BqServicesOperationsSource.ReadinessAsync(Service, evidence,
            [new BqListener(120, 54110, "127.0.0.1")], client, CancellationToken.None);
        var foreign = await BqServicesOperationsSource.ReadinessAsync(Service, evidence,
            [new BqListener(120, 54110, "127.0.0.1"), new BqListener(125, 54110, "::1")], client,
            CancellationToken.None);
        var inaccessible = await BqServicesOperationsSource.ReadinessAsync(Service, evidence, null, client,
            CancellationToken.None);
        var missing = await BqServicesOperationsSource.ReadinessAsync(Service, evidence, [], client,
            CancellationToken.None);
        var unsupported = await BqServicesOperationsSource.ReadinessAsync(Service with { ReadyMethod = "POST" },
            evidence, [new BqListener(120, 54110, "127.0.0.1")], client, CancellationToken.None);

        Assert.Equal(("unready", false, "readinessProbeFailed"), failed);
        Assert.Equal(("unready", false, "readinessOwnershipMismatch"), foreign);
        Assert.Equal(("unknown", null, "readinessOwnershipUnknown"), inaccessible);
        Assert.Equal(("unready", false, "readinessListenerMissing"), missing);
        Assert.Equal(("unknown", null, "readinessProbeUnsupported"), unsupported);
        Assert.Equal(new[] { HttpMethod.Get }, http.Methods);
        Assert.Null(BqServiceEvidence.LocalEndpoint("http://user:password@localhost/"));
        Assert.Null(BqServiceEvidence.LocalEndpoint("http://localhost.example.test/"));
    }

    [Theory]
    [InlineData("", "notApplicable")]
    [InlineData(",\"readyUrl\":null,\"readyJsonRpc\":false", "notApplicable")]
    [InlineData(",\"readyUrl\":false", "unknown")]
    [InlineData(",\"readyUrl\":1234", "unknown")]
    [InlineData(",\"readyHeaders\":{}", "unknown")]
    [InlineData(",\"readyMethod\":\"POST\"", "unknown")]
    public async Task MissingProbeIsDistinctFromMalformedOrIncompleteReadinessSettings(string settings, string expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $$"""
                {"services":[{"name":"homeops","executable":"dotnet.exe","match":"HomeOps"{{settings}} }]}
                """);
            var registration = Assert.Single(BqServiceEvidence.ReadRegistry(path));
            var evidence = BqServiceEvidence.Inspect(registration, new(Root, []), [LiveRoot]);
            var handler = new ProbeHandler(HttpStatusCode.OK);
            using var client = new HttpClient(handler);

            Assert.Equal(expected, (await BqServicesOperationsSource.ReadinessAsync(
                registration, evidence, [], client, CancellationToken.None)).Status);
            Assert.Empty(handler.Methods);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("application/json", 1, true, true, "ready")]
    [InlineData("text/event-stream", 1, true, true, "ready")]
    [InlineData("application/json", 2, true, true, "unready")]
    [InlineData("application/json", 1, false, true, "unready")]
    [InlineData("application/json", 1, true, false, "unready")]
    public async Task McpReadinessRequiresMatchingInitializeResultAndVerifiedListener(string mediaType,
        int responseId, bool initializeResult, bool includeErrorFreeResponse, string expected)
    {
        var registration = ReadMcpRegistration();
        var evidence = BqServiceEvidence.Inspect(registration, new(Root, []), [LiveRoot]);
        var result = initializeResult
            ? """{"protocolVersion":"2025-03-26","serverInfo":{"name":"PrivateMailMCP","version":"1"},"capabilities":{}}"""
            : "{}";
        var error = includeErrorFreeResponse ? "" : ""","error":{"code":-32603,"message":"Failed"}""";
        var json = $$"""{"jsonrpc":"2.0","id":{{responseId}},"result":{{result}}{{error}} }""";
        var body = mediaType == "text/event-stream" ? $"event: message\r\ndata: {json}\r\n\r\n" : json;
        var handler = new ProbeHandler(HttpStatusCode.OK, body, mediaType);
        using var client = new HttpClient(handler);

        var foreign = await BqServicesOperationsSource.ReadinessAsync(registration, evidence,
            [new(125, 8000, "127.0.0.1")], client, CancellationToken.None);
        Assert.Equal(("unready", false, "readinessOwnershipMismatch"), foreign);
        Assert.Empty(handler.Methods);

        var readiness = await BqServicesOperationsSource.ReadinessAsync(registration, evidence,
            [new(Root.Pid, 8000, "127.0.0.1")], client, CancellationToken.None);
        Assert.Equal(expected, readiness.Status);
        Assert.Equal(new[] { HttpMethod.Post }, handler.Methods);
        Assert.Equal(new[] { "application/json", "text/event-stream" }, handler.Accept.Order());
        using var request = JsonDocument.Parse(Assert.IsType<string>(handler.Body));
        Assert.Equal("initialize", request.RootElement.GetProperty("method").GetString());
        Assert.Equal(1, request.RootElement.GetProperty("id").GetInt32());
    }

    [Theory]
    [InlineData("ping", "127.0.0.1", "application/json, text/event-stream")]
    [InlineData("initialize", "example.test", "application/json, text/event-stream")]
    [InlineData("initialize", "127.0.0.1", "text/html")]
    public async Task UnsupportedMcpProbeConfigurationIsNeverSent(string method, string host, string accept)
    {
        var registration = ReadMcpRegistration(method, host, accept);
        var evidence = BqServiceEvidence.Inspect(registration, new(Root, []), [LiveRoot]);
        var handler = new ProbeHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);

        var readiness = await BqServicesOperationsSource.ReadinessAsync(registration, evidence,
            [new(Root.Pid, 8000, "127.0.0.1")], client, CancellationToken.None);
        Assert.Equal(("unknown", null, "readinessProbeUnsupported"), readiness);
        Assert.Empty(handler.Methods);
    }

    private static BqRegisteredService ReadMcpRegistration(string method = "initialize", string host = "127.0.0.1",
        string accept = "application/json, text/event-stream")
    {
        var path = Path.GetTempFileName();
        try
        {
            var body = $$"""
                {"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{
                    "protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"bq-readiness","version":"1"} } }
                """;
            File.WriteAllText(path, $$"""
                {"services":[{"name":"privatemail","executable":"dotnet.exe","match":"HomeOps",
                    "readyUrl":"http://{{host}}:8000/mcp","port":8000,"readyMethod":"POST",
                    "readyHeaders":{"Accept":"{{accept}}"},"readyJsonRpc":true,"readyBody":{{JsonSerializer.Serialize(body)}} }]}
                """);
            return Assert.Single(BqServiceEvidence.ReadRegistry(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ExternalOddmintResourcesRequireUniqueListenerAndKnownBinary()
    {
        var workspace = Path.GetFullPath(".");
        var directory = Path.Combine(workspace, "Oddmint");
        var app = new BqProcess(201, 200, "Oddmint.exe", FirstStart,
            Path.Combine(directory, "bin", "Oddmint.exe"), null);
        var lookalike = app with { Pid = 202, Executable = Path.Combine(workspace, "AnotherOddmint", "Oddmint.exe") };
        var endpoint = new Uri("http://localhost:5188/");
        var listener = new BqListener(201, 5188, "127.0.0.1");
        WindowsServiceRoot? Resolve(BqInventory inventory) =>
            BqServicesOperationsSource.TryResolveOddmintRoot(endpoint, inventory, directory, workspace, Now);

        Assert.Equal(new WindowsServiceRoot("oddmint", 201, FirstStart, "external"),
            Resolve(new([app, lookalike], [listener])));
        Assert.Null(Resolve(new([app], null)));
        Assert.Null(Resolve(new([app, lookalike], [listener with { Pid = lookalike.Pid }])));
        Assert.Null(Resolve(new([app, lookalike], [listener, listener with { Pid = lookalike.Pid, Address = "::1" }])));
    }


    [Fact]
    public void DeliberateStopAndUnknownDoNotCreateFailureEvents()
    {
        var history = new BqServiceTransitions();
        var events = new List<OperationsEvent>();
        history.Observe(Row(), Root.Pid, Now, events);
        var intentionallyStopped = Row("stopped", false, "none", "notRunning");
        history.Observe(intentionallyStopped, null, Now.AddMinutes(1), events);
        history.Observe(intentionallyStopped, null, Now.AddMinutes(2), events);
        history.Observe(Row(running: null, managing: "unknown"), null, Now.AddMinutes(3), events);
        history.Observe(Row(), Root.Pid, Now.AddMinutes(4), events);

        Assert.Empty(events);
    }

    [Fact]
    public void FailuresAndRecoveriesDebounceAcrossKnownObservations()
    {
        var history = new BqServiceTransitions();
        var events = new List<OperationsEvent>();
        history.Observe(Row(), Root.Pid, Now, events);
        var unready = Row(readiness: "unready");
        history.Observe(unready, Root.Pid, Now.AddMinutes(1), events);
        history.Observe(Row(readiness: "unknown"), Root.Pid, Now.AddMinutes(2), events);
        history.Observe(unready, Root.Pid, Now.AddMinutes(3), events);
        Assert.Empty(events);

        var observed = Now.AddMinutes(4);
        history.Observe(unready, Root.Pid, observed, events);
        history.Observe(unready, Root.Pid, Now.AddMinutes(5), events);
        history.Observe(Row(), Root.Pid, Now.AddMinutes(6), events);
        history.Observe(Row(), Root.Pid, Now.AddMinutes(7), events);
        Assert.Collection(events, failure =>
        {
            Assert.Equal("serviceReadinessLost", failure.Type);
            Assert.Null(failure.SourceTime);
            Assert.Equal(observed, failure.ObservedAt);
            Assert.Equal("transition", failure.Origin);
        }, recovery => Assert.Equal("serviceRecovered", recovery.Type));
    }

    [Fact]
    public void RestartCheckpointUsesOriginalBirthAndDoesNotReplayAcrossRestarts()
    {
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "history.json");
        try
        {
            var events = new List<OperationsEvent>();
            var history = new BqServiceTransitions();
            history.Load(path, Now);
            history.Observe(Row(), Root.Pid, Now, events);
            history.Save(path, Now);
            Assert.Empty(events);

            var restored = new BqServiceTransitions();
            var newStart = Now.AddMinutes(3);
            var observed = Now.AddMinutes(4);
            restored.Load(path, observed);
            var replacement = Row() with { ProcessStartedAt = newStart };
            var detected = restored.Observe(replacement, Root.Pid, observed, events);
            Assert.Equal(newStart, detected.LatestRestartAt);
            var restart = Assert.Single(events);
            Assert.Equal("serviceRestarted", restart.Type);
            Assert.Equal(newStart, restart.SourceTime);
            Assert.Equal(observed, restart.ObservedAt);
            Assert.Equal("event", restart.Origin);

            restored.Save(path, observed);
            Assert.DoesNotContain("dotnet", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
            events.Clear();
            var third = new BqServiceTransitions();
            third.Load(path, observed);
            Assert.Equal(newStart, third.Observe(replacement, Root.Pid, observed, events).LatestRestartAt);
            Assert.Empty(events);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            foreach (var temp in directory.EnumerateFiles()) temp.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void PresentationProjectionDoesNotContainProcessArgumentsOrRawExecutables()
    {
        var serialized = JsonSerializer.Serialize(new BqServicesData([Row()], [], "available", "available"));
        Assert.DoesNotContain(Root.Executable, serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Root.CommandLine, serialized, StringComparison.OrdinalIgnoreCase);
    }

    private static BqServiceStatus Row(string expected = "running", bool? running = true, string managing = "managed",
        string readiness = "ready") =>
        new("homeops", expected, "configured", running, managing, readiness, readiness == "ready" ? true : null,
            running == true ? FirstStart : null, null, null, 0, null);

    private sealed class ProbeHandler(HttpStatusCode status, string? content = null, string? mediaType = null)
        : HttpMessageHandler
    {
        internal List<HttpMethod> Methods { get; } = [];
        internal string? Body { get; private set; }
        internal string[] Accept { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            Accept = request.Headers.Accept.Select(header => header.ToString()).ToArray();
            if (request.Content is not null)
            {
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
            }

            return new HttpResponseMessage(status)
            {
                Content = content is null ? null : new StringContent(content, System.Text.Encoding.UTF8, mediaType)
            };
        }
    }
}