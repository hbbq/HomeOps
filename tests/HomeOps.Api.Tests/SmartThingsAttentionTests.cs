using HomeOps.Api.Acquisition;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class SmartThingsAttentionTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-17T10:00:00Z");
    private readonly string checkpoint = Path.Combine(Path.GetTempPath(), $"homeops-stream-{Guid.NewGuid():N}.json");

    [Fact]
    public void DisconnectCreatesAConfirmedEpisodeAndMobileConditionWithOrderedRecovery()
    {
        var attention = Open();
        var mobile = new MobileSmartThings();
        var stream = new SmartThingsStreamDiagnostics(Start);
        var before = Start.AddMinutes(5).AddSeconds(-1);
        Apply(attention, stream, before);
        Assert.Empty(Project(attention, before).Issues);
        Assert.Empty(mobile.Observe(attention.SmartThingsReadings(before)));

        var confirmed = Start.AddMinutes(5);
        Apply(attention, stream, confirmed);
        var issue = Assert.Single(Project(attention, confirmed).Issues);
        Assert.Equal("smartThingsDisconnected", issue.Rule);
        var activated = Assert.Single(Project(attention, confirmed).Transitions);
        Assert.Equal("attentionActivated", activated.Type);
        var condition = Assert.Single(mobile.Observe(attention.SmartThingsReadings(confirmed)));
        Assert.Equal("condition", condition.Kind);
        Assert.Equal("SmartThingsHealth", condition.Preference);
        Assert.Empty(mobile.Observe(attention.SmartThingsReadings(confirmed)));

        var later = confirmed.AddSeconds(15);
        Apply(attention, stream, later);
        Assert.Equal(issue.EpisodeId, Assert.Single(Project(attention, later).Issues).EpisodeId);
        Assert.Single(Project(attention, later).Transitions);
        Assert.Equal(condition.Id, Assert.Single(mobile.Observe(attention.SmartThingsReadings(later))).Id);

        var recovered = later.AddSeconds(15);
        attention = Open();
        stream = stream with { ConnectedSince = recovered, DisconnectedSince = null };
        Apply(attention, stream, recovered);
        var projection = Project(attention, recovered);
        Assert.Empty(projection.Issues);
        Assert.Equal(["attentionRecovered", "attentionActivated"], projection.Transitions.Select(item => item.Type));
        Assert.All(projection.Transitions, item => Assert.Equal(issue.EpisodeId, item.EpisodeId));
        var resolution = Assert.Single(new MobileSmartThings().Observe(Open().SmartThingsReadings(recovered)));
        Assert.Equal(("resolve", condition.Id, recovered), (resolution.Kind, resolution.Id, resolution.Timestamp));
    }

    [Fact]
    public void SilenceAndQuietDevicesRequireIndependentEvidence()
    {
        var observed = Start.AddHours(24);
        var stream = new SmartThingsStreamDiagnostics(Start)
        {
            ConnectedSince = observed.AddMinutes(-3), DisconnectedSince = null,
            Devices = [new(7, null, true, true, [4]), new(8, null, false, false, [5])]
        };
        var silent = Evaluate(stream, observed);
        Assert.Equal("bad", Signal(silent, "smartThingsSilent"));
        Assert.Equal("unknown", Signal(silent, "smartThingsQuietDevice", "7"));
        Assert.DoesNotContain(silent, row => row.Entity == "8");

        stream = stream with { LastMeasurementAt = observed.AddSeconds(-1) };
        var delivering = Evaluate(stream, observed);
        Assert.Equal("good", Signal(delivering, "smartThingsSilent"));
        Assert.Equal("bad", Signal(delivering, "smartThingsQuietDevice", "7"));
        stream = stream with { Devices = [new(7, observed, true, false, [])] };
        Assert.Equal("good", Signal(Evaluate(stream, observed), "smartThingsQuietDevice", "7"));
    }

    [Fact]
    public void DistinguishesPersistentAuthenticationAndProcessingFaultsFromTransientFailures()
    {
        var stream = new SmartThingsStreamDiagnostics(Start)
        {
            AuthenticationFailureSince = Start, ParserFailureSince = Start, MappingFailureSince = Start, StorageFailureSince = Start
        };
        var options = new AcquisitionOperationsOptions { StreamAuthenticationFailureMinutes = 2, StreamFaultMinutes = 3 };
        var transient = Evaluate(stream, Start.AddMinutes(1), options);
        var authentication = Evaluate(stream, Start.AddMinutes(2), options);
        var persistent = Evaluate(stream, Start.AddMinutes(3), options);
        Assert.Equal("unknown", Signal(transient, "smartThingsAuthentication"));
        Assert.Equal("bad", Signal(authentication, "smartThingsAuthentication"));
        Assert.Equal("good", Signal(Evaluate(stream, Start.AddMinutes(6), options), "smartThingsDisconnected"));
        foreach (var rule in new[] { "smartThingsParser", "smartThingsMapping", "smartThingsStorage" })
        {
            Assert.Equal("unknown", Signal(authentication, rule));
            Assert.Equal("bad", Signal(persistent, rule));
            Assert.Equal("good", Signal(Evaluate(new(Start) { ConnectedSince = Start }, Start.AddMinutes(4), options), rule));
        }
    }

    [Theory]
    [InlineData("awaiting-event")]
    [InlineData("stream-disconnected")]
    public void EventDrivenTemperatureDoesNotBecomeASeparateMissingSensorAlarm(string status)
    {
        var point = new OperationsMeasurement(3, "Room", "Temp", "temperature", "°C", 23, Start.AddDays(-2),
            null, true, [], null, null, status) { AcquisitionAttemptAt = Start };
        var entry = new OperationsSourceSnapshot("ready", "online", "fresh", Start, Start, Start, null,
            new HomeOperationsData([point]));
        var rows = AttentionRules.Evaluate("home", entry, new(), Start);
        Assert.Equal("unknown", Signal(rows, "sensor", "3"));
    }

    private AttentionEngine Open() => new(checkpoint, 90, NullLogger<AttentionEngine>.Instance);

    private static AttentionProjection Project(AttentionEngine engine, DateTimeOffset now) =>
        engine.Project(now, OverviewSelection.Default.IncludesRule);

    private static void Apply(AttentionEngine engine, SmartThingsStreamDiagnostics stream, DateTimeOffset now) =>
        engine.Apply("acquisition", now, Evaluate(stream, now));

    private static IReadOnlyList<AttentionObservation> Evaluate(SmartThingsStreamDiagnostics stream, DateTimeOffset now,
        AcquisitionOperationsOptions? options = null)
    {
        var data = new AcquisitionOperationsData([]) { Stream = stream };
        var source = new OperationsSourceSnapshot("ready", "online", "fresh", now, now, now, null, data);
        return AttentionRules.Evaluate("acquisition", source, options ?? new(), now);
    }

    private static string Signal(IReadOnlyList<AttentionObservation> rows, string rule, string entity = "stream") =>
        Assert.Single(rows, row => row.Rule == rule && row.Entity == entity).Signal;

    public void Dispose() => File.Delete(checkpoint);
}
