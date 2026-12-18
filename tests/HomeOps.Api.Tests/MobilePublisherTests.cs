using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class MobilePublisherTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T08:00:00Z");
    private static MobilePublisher Publisher() => new(null!, null!, new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> {
            ["Operations:Mobile:Push:CodexInput"] = "true",
            ["Operations:Mobile:Push:PrintCompleted"] = "true",
            ["Operations:Mobile:Push:SmartThingsHealth"] = "true"
        }).Build(), TimeProvider.System, NullLogger<MobilePublisher>.Instance);

    [Fact]
    public async Task OnlyCompleteFreshZeroResolvesCodex()
    {
        using var publisher = Publisher();
        var sink = new Sink();
        using var http = new HttpClient(sink) { BaseAddress = new("http://127.0.0.1:54136/local/") };
        var wait = new CodexDeveloperSummary(1, 0, 1, "partial", Now, Now.AddSeconds(18));
        publisher.ObserveCodex(wait, Now);
        await publisher.DeliverAsync(http, Now, default);
        var entry = Assert.Single(sink.Items);
        Assert.Equal("/local/condition", entry.Path);
        Assert.Equal("attention", entry.Json.GetProperty("priority").GetString());
        Assert.True(entry.Json.GetProperty("push").GetBoolean());
        var next = Now.AddSeconds(2);
        var zero = wait with { InputSessions = 0, Coverage = "observedScope", ObservedAt = next };
        publisher.ObserveCodex(zero with { Coverage = "partial" }, next);
        publisher.ObserveCodex(zero with { FreshUntil = next }, next);
        publisher.ObserveCodex(CodexDeveloperSummary.Unknown, next);
        publisher.ObserveCodex(zero with { ObservedAt = Now.AddSeconds(-1) }, next);
        await publisher.DeliverAsync(http, next, default);
        Assert.Single(sink.Items);
        publisher.ObserveCodex(zero, next);
        await publisher.DeliverAsync(http, next, default);
        Assert.Equal("/local/resolve", sink.Items.Last().Path);
        Assert.Equal("codex:awaiting-input", sink.Items.Last().Json.GetProperty("id").GetString());
    }

    [Fact]
    public async Task SmartThingsConditionsUseTheConfiguredAttentionPushPreference()
    {
        using var publisher = Publisher();
        var sink = new Sink();
        using var http = new HttpClient(sink) { BaseAddress = new("http://127.0.0.1:54136/local/") };
        publisher.Queue(new("condition", "smartthings:smartThingsDisconnected:acquisition:stream", "SmartThings",
            "SmartThings local stream disconnected", "", Now, Now.AddMinutes(1)));
        await publisher.DeliverAsync(http, Now, default);
        var entry = Assert.Single(sink.Items);
        Assert.Equal("/local/condition", entry.Path);
        Assert.Equal("attention", entry.Json.GetProperty("priority").GetString());
        Assert.True(entry.Json.GetProperty("push").GetBoolean());
    }

    [Fact]
    public async Task OutageCoalescesLiveStateAndRetriesAnEventWithoutInboxWrites()
    {
        using var publisher = Publisher();
        var sink = new Sink { Offline = true };
        using var http = new HttpClient(sink) { BaseAddress = new("http://127.0.0.1:54136/local/") };
        publisher.Queue(new("condition", "snapmaker:u1", "U1", "Printing", "", Now, Now.AddMinutes(1), 35));
        await Assert.ThrowsAsync<HttpRequestException>(() => publisher.DeliverAsync(http, Now, default));
        publisher.Queue(new("resolve", "snapmaker:u1", "U1", "Done", "", Now.AddSeconds(2)));
        publisher.Queue(new("event", "snapmaker:u1:completed:job", "U1", "Done", "", Now.AddSeconds(2)));
        publisher.Queue(new("event", "quota-reset:old", "Codex", "Old", "", Now.AddHours(-2)));
        publisher.Queue(new("condition", "roborock:s5", "Vacuum", "Cleaning", "", Now, Now.AddMinutes(1)));
        sink.Offline = false;
        await publisher.DeliverAsync(http, Now.AddSeconds(3), default);
        await publisher.DeliverAsync(http, Now.AddSeconds(4), default);
        Assert.Equal(3, sink.Items.Count);
        Assert.Contains(sink.Items, x => x.Path == "/local/resolve");
        Assert.Contains(sink.Items, x => x.Path == "/local/event" && x.Json.GetProperty("push").GetBoolean());
        Assert.Contains(sink.Items, x => x.Path == "/local/condition" && !x.Json.GetProperty("push").GetBoolean());
    }

    private sealed class Sink : HttpMessageHandler
    {
        internal bool Offline;
        internal readonly List<(string Path, JsonElement Json)> Items = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) throw new HttpRequestException();
            Items.Add((request.RequestUri!.AbsolutePath,
                JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token))));
            return new(HttpStatusCode.NoContent);
        }
    }
}
