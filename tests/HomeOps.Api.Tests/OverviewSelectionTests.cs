using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class OverviewSelectionTests
{
    [Fact]
    public void OverviewFiltersBeforeTakingTheLatestEventsAndPreservesHybridFeed()
    {
        var now = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
        var activity = new OperationsActivity("", Path.GetTempPath(), NullLogger<OperationsActivity>.Instance);
        var approved = new OperationsEvent("github:pr:2", "gitHub", "HomeOps", "pullRequestMerged",
            now.AddMinutes(-5), now, "info", "PR merged", "event");
        var routine = Enumerable.Range(0, 12)
            .Select(i => new OperationsEvent("wake:" + i, "resident", "Watcher", "wakeCompleted",
                now.AddSeconds(-i), now, "info", "Wake", "event"));
        var indirectQuant = approved with
        {
            Id = "oddmint-business:quant-123456",
            Source = "oddmintBusiness",
            Project = "Operations",
            Type = "boardDecision"
        };
        var labeledQuant = indirectQuant with { Id = "oddmint-business:789", Project = "Quant Lab" };
        var allowed = indirectQuant with { Id = "oddmint-business:456", SourceTime = now.AddMinutes(-3) };
        var internet = approved with { Id = "internet:1", Source = "internet", Project = null,
            Type = "internetOutage", SourceTime = null, ObservedAt = now.AddSeconds(1) };

        activity.Observe("gitHub", "online", now, [approved, .. routine, indirectQuant, labeledQuant, allowed, internet], null);

        Assert.Equal(new[] { internet.Id, allowed.Id, approved.Id }, activity.LatestOverview(now).Select(item => item.Id));
        Assert.All(activity.Latest(now), item => Assert.Equal("wakeCompleted", item.Type));
        Assert.Empty(activity.LatestOverview(now.AddDays(4)));
    }

    [Fact]
    public void OverviewExposesBoundedCandidatesWithoutChangingLegacyFeed()
    {
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var activity = new OperationsActivity("", Path.GetTempPath(), NullLogger<OperationsActivity>.Instance);
        var approved = Enumerable.Range(0, 140)
            .Select(i => new OperationsEvent("restart:" + i, "services", "Service" + i, "serviceRestarted",
                now.AddMinutes(-i), now, "info", "Restart", "event")).ToArray();

        activity.Observe("services", "online", now, approved, null);

        Assert.Equal(approved.Take(128).Select(item => item.Id), activity.LatestOverview(now).Select(item => item.Id));
        Assert.Equal(approved.Take(6).Select(item => item.Id), activity.Latest(now).Select(item => item.Id));
    }
}
