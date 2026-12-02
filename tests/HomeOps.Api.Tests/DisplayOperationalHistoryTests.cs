using HomeOps.Api.Displays.Physical;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DisplayOperationalHistoryTests
{
    private static readonly Guid Receiver = new("5e249be1-26ce-4416-b523-34490c4a0d41");

    [Fact]
    public void PersistsNewestBoundedEventsAndScopesThemToTheReceiver()
    {
        using var root = new TestDirectory();
        var clock = new TestClock();
        var history = Open(clock, root.Path);
        for (var index = 0; index < DisplayOperationalHistory.Capacity + 3; index++)
        {
            history.RecordAction("power", "off", "request-completed");
            clock.Advance();
        }

        var saved = history.Snapshot();
        Assert.Equal(DisplayOperationalHistory.Capacity, saved.Count);
        Assert.Equal(clock.GetUtcNow().AddSeconds(-1), saved[0].At);
        Assert.Equal(TestClock.Start.AddSeconds(3), saved[^1].At);
        Assert.Equal(saved.ToArray(), Open(clock, root.Path).Snapshot().ToArray());

        var differentReceiver = new DisplayOperationalHistory(clock, NullLogger<DisplayOperationalHistory>.Instance, root.Path);
        differentReceiver.Initialize("dfcc4f01-23de-4f4f-ad66-149bf400b0ec");
        Assert.Empty(differentReceiver.Snapshot());
        Assert.Single(Directory.GetFiles(root.DirectoryFor(Receiver)));
    }

    [Fact]
    public void RepeatedCastPollsOnlyRecordMeaningfulChangesAndDistinctCommands()
    {
        using var root = new TestDirectory();
        var clock = new TestClock();
        var history = Open(clock, root.Path);
        var cast = new DisplayControllerStatus("healthy", CastSessionId: "private-receiver-identifier",
            Ownership: "owned", HelperGeneration: 1);
        history.ObserveCast(cast);
        clock.Advance();
        history.ObserveCast(cast with { RecheckAt = clock.GetUtcNow() });
        var command = new DisplayCastCommandStatus("stop", "transport-error", clock.GetUtcNow());
        var recovery = cast with { State = "recovering", Reason = "stale-render-stop-requested", LastCommand = command };
        history.ObserveCast(recovery);
        clock.Advance();
        history.ObserveCast(recovery);
        history.ObserveCast(recovery with { HelperGeneration = 2 });

        var events = history.Snapshot();
        Assert.Equal(4, events.Count);
        Assert.Single(events.Where(e => e.Action == "stop" && e.Outcome == "transport-error"));
        Assert.Single(events.Where(e => e.Action == "helper" && e.Outcome == "restarted"));
        Assert.DoesNotContain("private-receiver-identifier", File.ReadAllText(root.HistoryFor(Receiver)));
    }

    [Fact]
    public void PresencePollsSkipRoutineCheckingAndMotionSamples()
    {
        var clock = new TestClock();
        var history = new DisplayOperationalHistory(clock, NullLogger<DisplayOperationalHistory>.Instance);
        var present = new DisplayPresenceStatus("auto", false, "on", false, "present",
            "motion-window-active", clock.GetUtcNow(), null, null, "fresh",
            true, clock.GetUtcNow(), clock.GetUtcNow(), clock.GetUtcNow(), 1800);
        history.ObservePresence(present);
        var initial = history.Snapshot().Count;
        clock.Advance();
        history.ObservePresence(present with { SensorStatus = "checking" });
        history.ObservePresence(present with { LastMotionAt = clock.GetUtcNow(), SensorConfirmedAt = clock.GetUtcNow() });
        Assert.Equal(initial, history.Snapshot().Count);

        history.ObservePresence(present with { SensorStatus = "stale", Held = true });
        history.ObservePresence(present with { SensorStatus = "checking", Held = true });
        history.ObservePresence(present with { Held = true });
        var events = history.Snapshot();
        Assert.Single(events.Where(e => e.Action == "hold" && e.Outcome == "held"));
        Assert.Single(events.Where(e => e.Action == "sensor" && e.Outcome == "stale"));
        Assert.Single(events.Where(e => e.Action == "sensor" && e.Outcome == "fresh"));
    }

    [Fact]
    public void AuthenticationObservationsExcludeRepeatedPowerCallResults()
    {
        var clock = new TestClock();
        var history = new DisplayOperationalHistory(clock, NullLogger<DisplayOperationalHistory>.Instance);
        var power = new DisplayPowerStatus("ready", "off", "unknown", "unknown", true,
            Authentication: "ready", LastAuthenticationOutcome: "request-completed", LastAuthenticationAt: clock.GetUtcNow());
        history.ObservePower(power);
        clock.Advance();
        history.ObservePower(power with { LastAuthenticationAt = clock.GetUtcNow() });
        Assert.Single(history.Snapshot());

        clock.Advance();
        history.ObservePower(power with { Authentication = "reauthorization-required",
            LastAuthenticationOutcome = "reauthorization-required", LastAuthenticationAt = clock.GetUtcNow() });
        Assert.Equal("reauthorization-required", history.Snapshot()[0].Outcome);
    }

    [Fact]
    public void OnlyRecognizedCodesSurviveSerializationAndReload()
    {
        using var root = new TestDirectory();
        var clock = new TestClock();
        var history = Open(clock, root.Path);
        history.RecordAction("dashboard", "restart", "bearer-opaque-secret", "HTTP reply body with a credential");
        history.RecordAction("credential-dump", "unsafe", "saved");
        var entry = Assert.Single(history.Snapshot());
        Assert.Equal("unknown", entry.Outcome);
        Assert.Null(entry.Reason);
        Assert.DoesNotContain("secret", File.ReadAllText(root.HistoryFor(Receiver)));
        Assert.Equal(entry, Assert.Single(Open(clock, root.Path).Snapshot()));
    }

    [Fact]
    public void InvalidPersistedHistoryDoesNotBlockRecording()
    {
        using var root = new TestDirectory();
        var clock = new TestClock();
        Directory.CreateDirectory(root.DirectoryFor(Receiver));
        File.WriteAllText(root.HistoryFor(Receiver), new string('x', 17_000));
        var history = Open(clock, root.Path);
        Assert.Empty(history.Snapshot());

        history.RecordAction("configuration", "save", "saved");
        Assert.Equal("saved", Assert.Single(Open(clock, root.Path).Snapshot()).Outcome);
    }

    private static DisplayOperationalHistory Open(TestClock clock, string root)
    {
        var history = new DisplayOperationalHistory(clock, NullLogger<DisplayOperationalHistory>.Instance, root);
        history.Initialize(Receiver.ToString("D"));
        return history;
    }

    private sealed class TestClock : TimeProvider
    {
        internal static DateTimeOffset Start { get; } = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        private DateTimeOffset _now = Start;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance() => _now = _now.AddSeconds(1);
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, $"display-history-{Guid.NewGuid():N}");

        internal string DirectoryFor(Guid id) =>
            System.IO.Path.Combine(Path, "BQ", "HomeOps", "PhysicalDisplay", id.ToString("N"));

        internal string HistoryFor(Guid id) => System.IO.Path.Combine(DirectoryFor(id), "operational-history.v1.json");

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
