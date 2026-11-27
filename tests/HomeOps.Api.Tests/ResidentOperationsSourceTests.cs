using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ResidentOperationsSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 20, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    [Fact]
    public void ProjectsProtectedFieldsAndReadsOnlyReviewedStatus()
    {
        var reading = Project(Now, new(), withEvent: true);

        var data = Assert.IsType<ResidentData>(reading.Data);
        var instance = Assert.Single(data.Instances);
        Assert.Equal(("healthy", "idle"), (instance.Health, instance.Activity));
        Assert.Equal(4L, instance.WakesSevenDays);
        Assert.Equal("startupCheck", Assert.Single(data.Connectors).Evidence);
        Assert.Equal(Now.AddHours(-1), Assert.Single(reading.Events!).SourceTime);
        Assert.Equal("event", reading.Events![0].Origin);
        var output = JsonSerializer.Serialize(reading);
        Assert.DoesNotContain("SECRET", output);
        Assert.DoesNotContain("prompt", output);
        Assert.DoesNotContain("decision", output);
    }

    [Fact]
    public void TokenWindowsCountKnownZeroDaysAndPreserveUnknownUsage()
    {
        var date = DateOnly.FromDateTime(Now.LocalDateTime);
        var days = Enumerable.Range(0, 7).Select(offset => new
        {
            date = date.AddDays(offset - 6),
            modelCalls = offset < 6 ? 0 : 1,
            recordedModelResponses = offset < 6 ? 0 : 1,
            inputTokens = offset < 6 ? (long?)null : 3000000000L,
            outputTokens = offset < 6 ? (long?)null : 120
        }).ToArray();
        var known = Assert.Single(Assert.IsType<ResidentData>(Project(Now, new(), daily: days).Data).Instances);
        Assert.Equal(3000000120L, known.TodayTokens);
        Assert.Equal(3000000120L, known.SevenDayTokens);

        days[0] = days[0] with { modelCalls = 1 };
        var partial = Assert.Single(Assert.IsType<ResidentData>(Project(Now, new(), daily: days).Data).Instances);
        Assert.Equal(3000000120L, partial.TodayTokens);
        Assert.Null(partial.SevenDayTokens);

        var missing = Assert.Single(Assert.IsType<ResidentData>(Project(Now, new()).Data).Instances);
        Assert.Null(missing.TodayTokens);
        Assert.Null(missing.SevenDayTokens);
    }

    [Fact]
    public void SameSnapshotAndStaleReadDoNotConfirmTransition()
    {
        var state = new ResidentTransitions();
        Assert.Empty(Project(Now.AddMinutes(-2), state).Events!);
        Assert.Empty(Project(Now.AddMinutes(-1.5), state, "failed").Events!);
        Assert.Empty(Project(Now.AddMinutes(-1.5), state, "failed").Events!);
        var stale = Project(Now.AddMinutes(-7), state, now: Now);
        Assert.True(stale.IsStale);
        Assert.Null(stale.Events);
        Assert.Equal(Now.AddMinutes(-7), stale.ObservedAt);
        Assert.Empty(Project(Now.AddMinutes(-1), state, "failed").Events!);
        var failureAt = Now.AddSeconds(-30);
        var item = Assert.Single(Project(failureAt, state, "failed").Events!);
        Assert.Equal("instanceUnhealthy", item.Type);
        Assert.Equal("transition", item.Origin);
        Assert.Equal(failureAt, item.ObservedAt);
        Assert.Null(item.SourceTime);

        Assert.Empty(Project(Now.AddSeconds(-8), state).Events!);
        Assert.Equal("instanceRecovered", Assert.Single(Project(Now, state).Events!).Type);
    }

    [Fact]
    public void DisabledAndReenabledAreMeaningfulTransitions()
    {
        var state = new ResidentTransitions();
        Assert.Empty(Project(Now.AddMinutes(-2), state, "disabled", false).Events!);
        Assert.Empty(Project(Now.AddMinutes(-1), state).Events!);
        Assert.Equal("instanceEnabled", Assert.Single(Project(Now, state).Events!).Type);
        Assert.Empty(Project(Now.AddSeconds(30), state, "disabled", false).Events!);
        Assert.Equal("instanceDisabled", Assert.Single(
            Project(Now.AddMinutes(1), state, "disabled", false).Events!).Type);
    }

    [Fact]
    public void InvalidVersionsAndFailedFileShapeAreRejected()
    {
        using var invalidVersion = JsonDocument.Parse("""{"schemaVersion":2}""");
        using var missingFields = JsonDocument.Parse("""{"schemaVersion":1,"observedAt":"2026-11-26T19:59:00Z"}""");

        Assert.Throws<InvalidDataException>(() =>
            ResidentOperationsSource.Project(invalidVersion.RootElement, Now, StaleAfter, new()));
        Assert.Throws<InvalidDataException>(() =>
            ResidentOperationsSource.Project(missingFields.RootElement, Now, StaleAfter, new()));
    }

    private static OperationsReading Project(DateTimeOffset observedAt, ResidentTransitions transitions,
        string health = "healthy", bool enabled = true, bool withEvent = false, DateTimeOffset? now = null,
        object? daily = null)
    {
        using var input = JsonSerializer.SerializeToDocument(new
        {
            schemaVersion = 1,
            observedAt,
            startedAt = Now.AddDays(-1),
            runtimeStatus = health == "failed" ? "degraded" : "ready",
            instances = new[]
            {
                new
                {
                    id = "gambit", name = "Gambit", enabled, running = enabled && health != "failed",
                    health, activity = enabled ? "idle" : "disabled",
                    wakesSevenDays = 4, decision = "SECRET", dailyActivity = daily ?? Array.Empty<object>(),
                }
            },
            connectors = new[]
            {
                new { id = "telegram", status = "ready", evidence = "startupCheck", monitoring = true,
                    prompt = "SECRET" }
            },
            events = withEvent ? new[]
            {
                new { id = "e36ff897-abb8-4ccc-885f-c584be05e686", type = "wakeCompleted", instanceId = "gambit",
                    occurredAt = Now.AddHours(-1), text = "SECRET" }
            } : [],
            prompt = "SECRET"
        });
        return ResidentOperationsSource.Project(input.RootElement, now ?? observedAt, StaleAfter, transitions);
    }
}
