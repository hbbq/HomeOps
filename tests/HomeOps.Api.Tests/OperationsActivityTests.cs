using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OperationsActivityTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 18, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"homeops-activity-{Guid.NewGuid():N}");

    [Fact]
    public void HistorySurvivesRestartWithOriginalSourceTimeAndNoDuplicate()
    {
        var sourceTime = Now.AddHours(-12);
        var history = Create();
        var item = Event("first", sourceTime, Now);
        var tooOld = Event("expired", Now.AddDays(-31), Now);
        history.Observe("oddmint", "online", Now, [item, tooOld], null);

        var restarted = Create();
        restarted.Observe("oddmint", "online", Now.AddMinutes(10), [item with { ObservedAt = Now.AddMinutes(10) }], null);
        var stored = Assert.Single(restarted.Latest(Now.AddMinutes(10)));
        Assert.Equal("first", stored.Id);
        Assert.Equal(sourceTime, stored.SourceTime);
        Assert.Equal(Now, stored.ObservedAt);
        Assert.Equal("event", stored.Origin);
    }

    [Fact]
    public void OutageDebouncesAndRecoveryRequiresEstablishedIncident()
    {
        var activity = Create();
        activity.Observe("oddmint", "online", Now, null, null);
        activity.Observe("oddmint", "offline", Now.AddSeconds(20), null, null);
        activity.Observe("oddmint", "online", Now.AddSeconds(40), null, null);
        Assert.Empty(activity.Latest(Now));

        activity.Observe("oddmint", "offline", Now.AddMinutes(1), null, null);
        var secondFailure = Now.AddMinutes(1).AddSeconds(20);
        activity.Observe("oddmint", "offline", secondFailure, null, null);
        activity.Observe("oddmint", "offline", Now.AddMinutes(2), null, null);
        var unavailable = Assert.Single(activity.Latest(Now.AddMinutes(2)));
        Assert.Equal("sourceUnavailable", unavailable.Type);
        Assert.Equal("transition", unavailable.Origin);
        Assert.Null(unavailable.SourceTime);
        Assert.Equal(secondFailure, unavailable.ObservedAt);

        activity.Observe("oddmint", "online", Now.AddMinutes(3), null, null);
        Assert.Equal(["sourceRecovered", "sourceUnavailable"], activity.Latest(Now.AddMinutes(3)).Select(x => x.Type));
    }

    [Fact]
    public void ProviderSignalsAreDistinctFromTheHomeOpsApi()
    {
        var activity = Create();
        activity.Observe("acquisition", "online", Now, null, new Dictionary<string, string> { ["smartThings"] = "online" });
        activity.Observe("acquisition", "online", Now.AddSeconds(15), null, new Dictionary<string, string> { ["smartThings"] = "offline" });
        activity.Observe("acquisition", "online", Now.AddSeconds(30), null, new Dictionary<string, string> { ["smartThings"] = "offline" });
        var outage = Assert.Single(activity.Latest(Now.AddSeconds(30)));
        Assert.Equal("homeOps", outage.Source);
        Assert.Contains("SmartThings", outage.Text);
    }

    [Fact]
    public void DecisionsHaveASilentBaselineAndOnlyNewGatesBecomeEvents()
    {
        var activity = Create();
        var first = new AgentControllerDecision("hbbq/HomeOps", 1, "awaiting_investigation_decision", "HomeOps");
        var second = new AgentControllerDecision("hbbq/HomeOps", 2, "awaiting_implementation_decision", "HomeOps");
        activity.Observe("agentController", "online", Now, null, null, [first]);
        Assert.Empty(activity.Latest(Now));
        activity.Observe("agentController", "online", Now.AddMinutes(1), null, null, [first, second]);
        activity.Observe("agentController", "online", Now.AddMinutes(2), null, null, [second, first]);
        var decision = Assert.Single(activity.Latest(Now.AddMinutes(2)));
        Assert.Equal("ownerDecisionWaiting", decision.Type);
        Assert.Equal("HomeOps", decision.Project);
        Assert.Null(decision.SourceTime);
        Assert.Equal(Now.AddMinutes(1), decision.ObservedAt);
        Assert.Contains("implementationsbeslut", decision.Text);

        var restarted = Create();
        restarted.Observe("agentController", "online", Now.AddMinutes(3), null, null, [first, second]);
        Assert.Equal(decision, Assert.Single(restarted.Latest(Now.AddMinutes(3))));
    }

    [Fact]
    public void RepeatedFailureEventsAreCollapsedInFeed()
    {
        var activity = Create();
        var one = Event("one", Now.AddMinutes(-20), Now) with { Severity = "warning" };
        var two = Event("two", Now.AddMinutes(-15), Now) with { Severity = "warning" };
        var three = Event("three", Now.AddMinutes(-2), Now) with { Severity = "warning" };
        activity.Observe("oddmint", "online", Now, [three, two, one], null);
        Assert.Equal(["three", "one"], activity.Latest(Now).Select(x => x.Id));
    }

    [Fact]
    public void OddmintProjectsTypedActivityWithoutFreeTextAndSkipsDemo()
    {
        const string snapshot = """
            {"utc":"2026-11-26T18:00:00Z","oddtime":"202611-26-18 0:0:00 Oddtime","isDemo":false,
             "agents":[{"name":"Iris","role":"Investigator","workStatus":"Running"}],
             "activity":[
                {"id":"f2ec2ae6-c370-4d56-86ca-51675c514145","type":"RunStarted",
                 "createdAt":"2026-11-26T17:59:30Z","role":"Investigator","message":"private task title"},
                {"id":"0e3a73c3-b643-410d-a8db-6026c569f7ff","type":"DispatchScheduler",
                 "createdAt":"2026-11-26T18:00:00Z","message":"routine"}
              ]}
            """;
        using var live = JsonDocument.Parse(snapshot);
        var item = Assert.Single(OddmintOperationsSource.Project(live.RootElement, Now).Events!);
        Assert.Equal("workStarted", item.Type);
        Assert.Equal("Iris påbörjade ett uppdrag.", item.Text);
        Assert.Equal(Now.AddSeconds(-30), item.SourceTime);
        Assert.Equal(Now, item.ObservedAt);

        using var demo = JsonDocument.Parse(snapshot.Replace("\"isDemo\":false", "\"isDemo\":true", StringComparison.Ordinal));
        Assert.Null(OddmintOperationsSource.Project(demo.RootElement, Now).Events);
    }

    private static OperationsEvent Event(string id, DateTimeOffset happened, DateTimeOffset observed) =>
        new(id, "oddmint", null, "workCompleted", happened, observed, "info", "Arbete slutfört.", "event");

    private OperationsActivity Create() =>
        new("activity.json", _directory, NullLogger<OperationsActivity>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
