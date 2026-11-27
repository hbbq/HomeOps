using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ExternalOperationsSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 18, 15, 0, TimeSpan.Zero);

    [Fact]
    public void AgentController_UsesRefreshTimeAndAggregatesWorkflowStatesWithoutReadingTitles()
    {
        using var snapshot = JsonDocument.Parse("""
            {
              "refreshed_at": "2026-11-26T17:00:00+01:00",
              "repositories": {
                "hbbq/HomeOps": {"name":"homeops","items":[
                  {"state":"implementation_in_progress","title":"private title"},
                  {"state":"queued_implementation"},
                  {"state":"awaiting_implementation_decision"},
                  {"state":"needs_input"},
                  {"state":"new_state"}
                ]},
                "hbbq/Oddmint": {"name":"oddmint","items":[{"state":"open_pull_request"}]}
              },
              "schema_version":1
            }
            """);

        var reading = AgentControllerOperationsSource.Project(snapshot.RootElement, Now);

        Assert.Equal(Now.AddHours(-2).AddMinutes(-15), reading.ObservedAt);
        var data = Assert.IsType<AgentControllerData>(reading.Data);
        Assert.Equal((6, 1, 1, 2, 1, 1), (data.Total, data.Active, data.Queued, data.Awaiting, data.Blocked, data.Other));
        Assert.Equal(new[] { "HomeOps", "Oddmint" }, data.Projects.Select(project => project.Name));
        Assert.DoesNotContain("private title", JsonSerializer.Serialize(data));
        Assert.DoesNotContain("hbbq/", JsonSerializer.Serialize(data));
    }

    [Theory]
    [InlineData("""{"schema_version":2,"refreshed_at":"2026-11-26T18:14:00Z","repositories":{}}""")]
    [InlineData("""{"schema_version":1,"refreshed_at":"2026-11-26T20:00:00Z","repositories":{}}""")]
    [InlineData("""{"schema_version":1,"refreshed_at":"2026-11-26T18:14:00","repositories":{}}""")]
    [InlineData("""{"schema_version":1,"refreshed_at":"2026-11-26T18:14:00Z","repositories":{"hbbq/HomeOps":{"items":[{}]}}}""")]
    [InlineData("""{"schema_version":1,"refreshed_at":"2026-11-26T18:14:00Z"}""")]
    public void AgentController_RejectsInvalidOrIncompleteSnapshot(string payload)
    {
        using var snapshot = JsonDocument.Parse(payload);

        Assert.Throws<InvalidDataException>(() => AgentControllerOperationsSource.Project(snapshot.RootElement, Now));
    }

    [Fact]
    public void Oddmint_UsesActualWorkStatesAndPreservesUnknownQueue()
    {
        using var snapshot = JsonDocument.Parse("""
            {
              "utc":"2026-11-26T18:14:00Z",
              "oddtime":"202611-26-18 1:4:00 Oddtime",
              "schedule":"Arbetstid",
              "mode":"Autonomous",
              "isDemo":false,
              "isMonaBusy":true,
              "agents":[
                {"name":"Mona","role":"CEO","state":"Idle","workStatus":null},
                {"name":"Iris","role":"Investigator","state":"Walking","workStatus":"Running","assignment":"private task"},
                {"name":"Mira","role":"Communications","state":"Walking","workStatus":"Completed"},
                {"name":"Ada","role":"Analyst","state":"Working","workStatus":"Queued"}
              ]
            }
            """);

        var reading = OddmintOperationsSource.Project(snapshot.RootElement, Now);
        var data = Assert.IsType<OddmintData>(reading.Data);

        Assert.Equal(Now.AddMinutes(-1), reading.ObservedAt);
        Assert.Equal("autonomous", data.Mode);
        Assert.Equal(2, data.ActiveCount);
        Assert.Null(data.QueuedCount);
        Assert.Equal(new[] { "active", "active", "idle", "queued" }, data.Staff.Select(member => member.Status));
        Assert.DoesNotContain("private task", JsonSerializer.Serialize(data));
    }

    [Fact]
    public void Oddmint_ChangesToClockAloneDoNotChangeTheWorkKey()
    {
        using var earlier = JsonDocument.Parse("""
            {"utc":"2026-11-26T18:14:00Z","oddtime":"202611-26-18 1:4:00 Oddtime","isDemo":false,"agents":[],"queue":[]}
            """);
        using var later = JsonDocument.Parse("""
            {"utc":"2026-11-26T18:15:00Z","oddtime":"202611-26-18 1:5:00 Oddtime","isDemo":false,"agents":[],"queue":[]}
            """);

        var previous = OddmintOperationsSource.Project(earlier.RootElement, Now);
        var next = OddmintOperationsSource.Project(later.RootElement, Now);

        Assert.NotEqual(previous.ObservedAt, next.ObservedAt);
        Assert.Equal(previous.ChangeKey, next.ChangeKey);
    }

    [Fact]
    public void Oddmint_WithholdsDemoStaffAndQueue()
    {
        using var snapshot = JsonDocument.Parse("""
            {"utc":"2026-11-26T18:14:00Z","oddtime":"202611-26-18 1:4:00 Oddtime","isDemo":true,
              "agents":[{"name":"Iris","role":"Investigator","workStatus":"Running"}],"queue":[{}]}
            """);

        var data = Assert.IsType<OddmintData>(OddmintOperationsSource.Project(snapshot.RootElement, Now).Data);

        Assert.True(data.IsDemo);
        Assert.Empty(data.Staff);
        Assert.Null(data.ActiveCount);
        Assert.Null(data.QueuedCount);
    }

    [Theory]
    [InlineData("""{"utc":"2026-11-26T18:14:00Z","oddtime":"202611-26-18 1:4:00 Oddtime","agents":[]}""")]
    [InlineData("""{"utc":"2026-11-26T21:14:00Z","oddtime":"202611-26-18 1:4:00 Oddtime","isDemo":false,"agents":[]}""")]
    [InlineData("""{"utc":"2026-11-26T18:14:00Z","oddtime":"invalid","isDemo":false,"agents":[]}""")]
    public void Oddmint_RejectsInvalidClockOrMissingDemoIndicator(string payload)
    {
        using var snapshot = JsonDocument.Parse(payload);

        Assert.Throws<InvalidDataException>(() => OddmintOperationsSource.Project(snapshot.RootElement, Now));
    }
}
