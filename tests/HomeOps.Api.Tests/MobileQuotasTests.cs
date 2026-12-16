using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class MobileQuotasTests
{
    private static readonly DateTimeOffset Reset = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(35);

    [Theory]
    [InlineData("codex/primary", 300)]
    [InlineData("codex/secondary", 10080)]
    public void ForwardsOnlyObservedCodexResetsOnce(string id, int minutes)
    {
        var quotas = new MobileQuotas();
        const string key = "codexCapacity";
        var before = Snapshot(key, id, minutes, 95, Reset, Reset.AddMinutes(-1));
        var after = Snapshot(key, id, minutes, 2, Reset.AddMinutes(minutes), Reset.AddMinutes(1));
        var events = CodexCapacitySource.ObservedChanges(((CodexCapacityData)before.Data!).Windows,
            ((CodexCapacityData)after.Data!).Windows, Reset.AddMinutes(1));
        Assert.Empty(quotas.Observe(key, before, Reset, StaleAfter));
        Assert.Empty(quotas.Observe(key, after with { Status = "offline" }, Reset.AddMinutes(1), StaleAfter, events));
        var post = Assert.Single(quotas.Observe(key, after, Reset.AddMinutes(1), StaleAfter, events));
        Assert.Equal(Assert.Single(events).Id, post.Id);
        Assert.Equal("event", post.Kind);
        Assert.Empty(quotas.Observe(key, after, Reset.AddMinutes(2), StaleAfter, events));
        Assert.Empty(new MobileQuotas().Observe(key, after, Reset.AddMinutes(2), StaleAfter, events));
    }

    [Theory]
    [InlineData("claudeCapacity", "Claude", "five_hour", 300)]
    [InlineData("claudeCapacity", "Claude", "seven_day", 10080)]
    [InlineData("claudeCapacity", "Claude", "seven_day_fable", 10080)]
    public void ConfirmsEachSupportedWindowOnce(string source, string service, string id, int minutes)
    {
        var quotas = new MobileQuotas();
        var before = Snapshot(source, id, minutes, 83, Reset, Reset.AddMinutes(-4));
        var expired = Snapshot(source, id, minutes, 83, Reset, Reset.AddMinutes(2));
        var after = Snapshot(source, id, minutes, 1, Reset.AddMinutes(minutes + 4), Reset.AddMinutes(5));

        Assert.Empty(quotas.Observe(source, before, Reset, StaleAfter));
        Assert.Empty(quotas.Observe(source, expired, Reset.AddMinutes(2), StaleAfter));
        var post = Assert.Single(quotas.Observe(source, after, Reset.AddMinutes(5), StaleAfter));
        Assert.Equal("event", post.Kind);
        Assert.Equal($"quota-reset:{source}:{id}:{Reset.ToUnixTimeSeconds()}", post.Id);
        Assert.Equal(service, post.Source);
        Assert.Contains(service, post.Title);
        Assert.Equal(Reset, post.Timestamp);
        Assert.Empty(quotas.Observe(source, after, Reset.AddMinutes(6), StaleAfter));
        Assert.Empty(quotas.Observe(source, before, Reset.AddMinutes(6), StaleAfter));
        Assert.Empty(new MobileQuotas().Observe(source, after, Reset.AddMinutes(6), StaleAfter));
    }

    [Theory]
    [InlineData(-1, 1, 300, 300, "appServer", "fresh")]
    [InlineData(2, 1, 300, 0, "appServer", "fresh")]
    [InlineData(2, 1, 300, 1, "appServer", "fresh")]
    [InlineData(2, 83, 300, 300, "appServer", "fresh")]
    [InlineData(2, 1, 240, 240, "appServer", "fresh")]
    [InlineData(2, 1, 300, 300, "agentController", "fresh")]
    [InlineData(2, 1, 300, 300, "appServer", "stale")]
    [InlineData(38, 1, 300, 300, "appServer", "fresh")]
    public void RejectsUnconfirmedChanges(int observedOffset, int used, int minutes, int nextOffset,
        string producer, string freshness)
    {
        const string source = "claudeCapacity";
        const string id = "five_hour";
        var quotas = new MobileQuotas();
        var before = Snapshot(source, id, 300, 83, Reset, Reset.AddMinutes(-4));
        var observed = Reset.AddMinutes(observedOffset);
        var after = Snapshot(source, id, minutes, used, Reset.AddMinutes(nextOffset), observed, producer)
            with { Freshness = freshness };

        Assert.Empty(quotas.Observe(source, before, Reset.AddMinutes(-4), StaleAfter));
        Assert.Empty(quotas.Observe(source, after, observed, StaleAfter));
    }

    [Fact]
    public void RequiresFreshSuccessfulReadings()
    {
        const string source = "claudeCapacity";
        const string id = "five_hour";
        var before = Snapshot(source, id, 300, 83, Reset, Reset.AddMinutes(-4));
        var observed = Reset.AddMinutes(2);
        var after = Snapshot(source, id, 300, 1, Reset.AddMinutes(300), observed);
        var quotas = new MobileQuotas();

        Assert.Empty(quotas.Observe(source, before, Reset, StaleAfter));
        Assert.Empty(quotas.Observe(source, after with { LastSuccessAt = null }, observed, StaleAfter));
        Assert.Empty(quotas.Observe(source, after with { LastSuccessAt = observed.AddHours(-1) }, observed, StaleAfter));
        Assert.Empty(quotas.Observe(source, after with { Availability = "offline" }, observed, StaleAfter));
        Assert.Empty(quotas.Observe(source, after, observed.AddSeconds(-1), StaleAfter));
        Assert.Single(quotas.Observe(source, after, observed, StaleAfter));
    }

    private static OperationsSourceSnapshot Snapshot(string source, string window, int minutes, decimal used,
        DateTimeOffset reset, DateTimeOffset observed, string producer = "appServer")
    {
        object data = source == "codexCapacity"
            ? new CodexCapacityData(producer, [new(window, "Codex", used, 100 - used, minutes, reset, null)], [],
                null, null, null)
            : new ClaudeCapacityData([new(window, "Claude", used, 100 - used, minutes, reset,
                reset > observed ? "active" : "expired")], [], null, producer);
        return new("ready", "online", "fresh", observed, observed, observed, null, data);
    }
}
