using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AttentionEngineTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "homeops-attention-" + Guid.NewGuid().ToString("N"));
    private string Checkpoint => Path.Combine(_directory, "attention.json");
    private AttentionEngine Open(int days = 90) => new(Checkpoint, days, NullLogger<AttentionEngine>.Instance);
    private static DateTimeOffset At(int seconds) => Start.AddSeconds(seconds);
    private static AttentionObservation Sample(int seconds, string signal, string source = "windows",
        string entity = "machine", string rule = "cpu", int samples = 2, int duration = 0, string coverage = "fresh") =>
        new(rule, source, "Windows", entity, "Display name", signal == "bad" ? "CPU load high" : "CPU load",
            "warning", At(seconds), signal, coverage, samples, TimeSpan.FromSeconds(duration), TimeSpan.FromSeconds(45));
    private static AttentionProjection Read(AttentionEngine e, int seconds) => e.Project(At(seconds), _ => true);
    private static void Send(AttentionEngine e, int seconds, params AttentionObservation[] observations) =>
        e.Apply("windows", At(seconds), observations);

    [Fact]
    public void InterruptedSequencesHysteresisAndRecurrence()
    {
        var engine = Open();
        Assert.False(Read(engine, 0).Complete);
        Send(engine, 0, Sample(0, "good"));
        Assert.True(Read(engine, 0).Complete);
        Send(engine, 1, Sample(1, "bad"));
        Assert.False(Read(engine, 1).Complete);
        Send(engine, 2, Sample(2, "hold"));
        Assert.True(Read(engine, 2).Complete);
        Assert.Empty(Read(engine, 2).Transitions);
        Send(engine, 3, Sample(3, "bad"));
        Send(engine, 4, Sample(4, "bad"));
        var issue = Assert.Single(Read(engine, 4).Issues);
        Assert.Equal(At(3), issue.FirstObservedAt);
        Assert.Equal(At(4), issue.ConfirmedAt);
        Send(engine, 5, Sample(5, "good"));
        Assert.Equal(At(5), Assert.Single(Read(engine, 5).Issues).FirstRecoveryAt);
        Send(engine, 6, Sample(6, "hold"));
        Assert.Null(Assert.Single(Read(engine, 6).Issues).FirstRecoveryAt);
        Send(engine, 7, Sample(7, "good"));
        Send(engine, 8, Sample(8, "good"));
        var resolved = Read(engine, 8);
        Assert.Empty(resolved.Issues);
        Assert.True(resolved.Complete);
        Assert.Equal(["attentionRecovered", "attentionActivated"], resolved.Transitions.Select(item => item.Type));
        Assert.All(resolved.Transitions, item => Assert.Equal(issue.EpisodeId, item.EpisodeId));
        var history = JsonSerializer.Deserialize<AttentionCheckpoint>(File.ReadAllText(Checkpoint), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var episode = Assert.Single(history!.Closed);
        Assert.Equal(At(7), episode.FirstRecoveryAt);
        Assert.Equal(At(8), episode.RecoveredAt);
        Assert.Equal(2, episode.RecoverySamples);
        Send(engine, 9, Sample(9, "bad"));
        Send(engine, 10, Sample(10, "bad"));
        var recurrence = Assert.Single(Read(engine, 10).Issues);
        Assert.Equal(issue.Id, recurrence.Id);
        Assert.NotEqual(issue.EpisodeId, recurrence.EpisodeId);
        Assert.Equal(3, Read(engine, 10).Transitions.Count);
    }

    [Fact]
    public void RestartAtEachStagePreservesMarkersWindowsEventsAndObservationTimes()
    {
        var engine = Open();
        Send(engine, 1, Sample(1, "good"));
        engine = Open();
        Send(engine, 2, Sample(2, "bad"));
        engine = Open();
        Send(engine, 3, Sample(2, "bad"));
        Assert.Empty(Read(engine, 3).Issues);
        Send(engine, 4, Sample(4, "bad"));
        var active = Assert.Single(Read(engine, 4).Issues);
        engine = Open();
        Assert.Equal(active, Assert.Single(Read(engine, 4).Issues));
        Assert.Equal("stale", Assert.Single(Read(engine, 100).Issues).Coverage);
        Send(engine, 5, Sample(5, "good"));
        engine = Open();
        Assert.Equal(At(5), Assert.Single(Read(engine, 5).Issues).FirstRecoveryAt);
        Send(engine, 6, Sample(5, "good"));
        Assert.Equal(1, Read(engine, 6).Total);
        Send(engine, 7, Sample(7, "good"));
        var ids = Read(engine, 7).Transitions.Select(item => item.Id).ToArray();
        engine = Open();
        Send(engine, 8, Sample(4, "bad"));
        Assert.Equal(0, Read(engine, 8).Total);
        Assert.Equal(ids, Read(engine, 8).Transitions.Select(item => item.Id));
    }

    [Fact]
    public void DurationRequiresContinuousNewObservationsAndSourceErrorsInterruptRecovery()
    {
        var engine = Open();
        AttentionObservation Resource(int at, string signal) => Sample(at, signal, duration: 30);
        Send(engine, 0, Resource(0, "bad"));
        Send(engine, 5, Resource(0, "bad"));
        Send(engine, 60, Resource(60, "bad"));
        Send(engine, 80, Resource(80, "bad"));
        Assert.Empty(Read(engine, 80).Issues);
        Send(engine, 91, Resource(91, "bad"));
        var issue = Assert.Single(Read(engine, 91).Issues);
        Assert.Equal(At(60), issue.FirstObservedAt);
        Send(engine, 95, Resource(95, "good"));
        Send(engine, 100, Sample(100, "unknown", coverage: "unavailable"));
        var offline = Assert.Single(Read(engine, 100).Issues);
        Assert.Equal("unavailable", offline.Coverage);
        Assert.Equal(At(95), offline.LastObservedAt);
        Assert.Null(offline.FirstRecoveryAt);
        Send(engine, 110, Resource(94, "good"));
        Send(engine, 111, Resource(95, "good"));
        Assert.Equal(offline, Assert.Single(Read(engine, 111).Issues));
        Send(engine, 175, Resource(110, "good"));
        Assert.Equal("stale", Assert.Single(Read(engine, 175).Issues).Coverage);
        Send(engine, 176, Resource(176, "good"));
        Assert.Equal(At(176), Assert.Single(Read(engine, 176).Issues).FirstRecoveryAt);
        Send(engine, 207, Resource(207, "good"));
        Assert.Equal(0, Read(engine, 207).Total);
    }

    [Fact]
    public void MissingEvidenceAndExplicitlyCompleteEnumerationsHaveDifferentOutcomes()
    {
        var engine = Open();
        Send(engine, 0, Sample(0, "bad", samples: 1));
        Send(engine, 1);
        Assert.Equal("unevaluable", Assert.Single(Read(engine, 1).Issues).Coverage);
        Send(engine, 2, Sample(2, "na", coverage: "notApplicable"));
        Assert.False(Read(engine, 2).Complete);
        Assert.Equal(1, Read(engine, 2).Total);
        Send(engine, 3, Sample(3, "good", entity: "*", samples: 1));
        Assert.True(Read(engine, 3).Complete);
        Assert.Empty(Read(engine, 3).Issues);
    }

    [Fact]
    public void ReadOnlyProjectionsKeepIndependentIdentitiesFilterCoverageAndAgeTogether()
    {
        var engine = Open();
        Send(engine, 1, Sample(1, "bad", entity: "a:b", samples: 1),
            Sample(1, "bad", entity: "a%3Ab", samples: 1), Sample(1, "na", rule: "unused", coverage: "notApplicable"),
            Sample(1, "unknown", rule: "reserve", coverage: "limited"));
        var all = Read(engine, 1);
        Assert.False(all.Complete);
        var bytes = File.ReadAllBytes(Checkpoint);
        for (int i = 0; i < 20; i++)
        {
            var overview = engine.Project(At(i + 1), rule => rule != "reserve");
            Assert.True(overview.Complete);
            Assert.Equal(2, overview.Total);
            Assert.Equal(2, overview.Issues.Select(issue => issue.Id).Distinct().Count());
            Assert.Equal(2, overview.Transitions.Count);
        }
        Send(engine, 2, Sample(1, "bad", entity: "a:b", samples: 1),
            Sample(1, "bad", entity: "a%3Ab", samples: 1), Sample(1, "na", rule: "unused", coverage: "notApplicable"),
            Sample(1, "unknown", rule: "reserve", coverage: "limited"));
        Assert.Equal(bytes, File.ReadAllBytes(Checkpoint));
    }

    [Fact]
    public void StorageFailureKeepsCommittedViewAndRetriesWithoutDuplicateTransitions()
    {
        var engine = Open();
        Send(engine, 0, Sample(0, "good"));
        Directory.CreateDirectory(Checkpoint + ".new");
        Send(engine, 1, Sample(1, "bad", samples: 1));
        Assert.Empty(Read(engine, 1).Issues);
        Assert.False(Read(engine, 1).Complete);
        Directory.Delete(Checkpoint + ".new");
        Send(engine, 12, Sample(12, "bad", samples: 1));
        var restored = Read(Open(), 12);
        Assert.Equal(At(1), Assert.Single(restored.Issues).FirstObservedAt);
        Assert.Single(restored.Transitions);
    }

    [Fact]
    public void UnreadableCheckpointIsPreservedUntilRecovery()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Checkpoint, "{broken");
        var engine = Open();
        Send(engine, 0, Sample(0, "bad", samples: 1));
        Assert.False(Read(engine, 0).Complete);
        Assert.Equal("{broken", File.ReadAllText(Checkpoint));
        File.Delete(Checkpoint);
        Send(engine, 61, Sample(61, "bad", samples: 1));
        Assert.Equal(1, Read(Open(), 61).Total);
    }

    [Fact]
    public void RetentionPrunesEntireClosedEpisodeAndRetainsActive()
    {
        var engine = Open(days: 1);
        Send(engine, 0, Sample(0, "bad", samples: 1), Sample(0, "bad", entity: "other", samples: 1));
        Send(engine, 1, Sample(1, "good", samples: 1), Sample(1, "bad", entity: "other", samples: 1));
        Send(engine, 86402, Sample(86402, "good", samples: 1), Sample(86402, "bad", entity: "other", samples: 1));
        var view = Read(Open(1), 86402);
        Assert.Equal("other", Assert.Single(view.Issues).Entity);
        Assert.Equal("attentionActivated", Assert.Single(view.Transitions).Type);
    }

    [Fact]
    public void FirstUnknownInterruptsOlderDelayedEvidenceWithoutCreatingAnEpisode()
    {
        var engine = Open();
        Send(engine, 10, Sample(10, "unknown", coverage: "unavailable"));
        engine = Open();
        Send(engine, 11, Sample(11, "unknown", coverage: "unavailable"));
        Send(engine, 12, Sample(11, "bad", samples: 1));
        Assert.Empty(Read(engine, 12).Issues);
        Send(engine, 13, Sample(13, "bad", samples: 1));
        var issue = Assert.Single(Read(engine, 13).Issues);
        Assert.Equal("fresh", issue.Freshness);
        Assert.Equal("stale", Assert.Single(Read(engine, 90).Issues).Freshness);
    }

    [Fact]
    public void CompleteMembershipWatermarkPreventsReplayAfterRemovedEntityIsPruned()
    {
        var engine = Open();
        Send(engine, 1, Sample(1, "good", entity: "*"), Sample(1, "bad", samples: 1));
        Send(engine, 2, Sample(2, "good", entity: "*", samples: 1));
        Send(engine, 3, Sample(3, "good", entity: "*", samples: 1));
        engine = Open();
        Assert.Single(Read(engine, 3).Coverage);
        Send(engine, 4, Sample(4, "good", entity: "*"), Sample(1, "bad", samples: 1));
        Assert.Empty(Read(engine, 4).Issues);
        Assert.Equal(2, Read(engine, 4).Transitions.Count);
        Send(engine, 5, Sample(5, "good", entity: "*"), Sample(5, "bad", samples: 1));
        Assert.Equal(1, Read(engine, 5).Total);
    }

    [Fact]
    public void DormantEntitiesAgeOutWithoutDroppingActiveOrExplicitlyPresentRows()
    {
        var engine = Open(1);
        Send(engine, 1, Sample(1, "good", entity: "removed"), Sample(1, "bad", entity: "active", samples: 1));
        Send(engine, 300, Sample(300, "good", entity: "present"));
        Send(engine, 86403, Sample(86403, "good", entity: "present"));
        var projection = Read(Open(1), 86403);
        Assert.DoesNotContain(projection.Coverage, item => item.Entity == "removed");
        Assert.Equal("active", Assert.Single(projection.Issues).Entity);
        Assert.Contains(projection.Coverage, item => item.Entity == "present");
    }

    [Fact]
    public void InvalidStoragePathRemainsUnavailable()
    {
        var engine = new AttentionEngine(null, 90, NullLogger<AttentionEngine>.Instance);
        Send(engine, 0, Sample(0, "bad", samples: 1));
        Assert.False(Read(engine, 0).Complete);
        Assert.Empty(Read(engine, 0).Issues);
    }
    [Theory]
    [InlineData("unknown", "unevaluable")]
    [InlineData("unknown", "unavailable")]
    [InlineData("unknown", "limited")]
    [InlineData("unknown", "stale")]
    [InlineData("na", "notApplicable")]
    public void OldPayloadMarkerPreservesExplicitAssessment(string signal, string quality)
    {
        var engine = Open();
        Send(engine, 100, Sample(1, signal, entity: "*", coverage: quality));
        var coverage = Assert.Single(Read(Open(), 300).Coverage);
        Assert.Equal(quality, coverage.Status);
        Assert.Null(coverage.LastObservedAt);
        Assert.Equal("unknown", coverage.Freshness);
    }

    [Theory]
    [InlineData("unknown", "unavailable")]
    [InlineData("na", "notApplicable")]
    public void CurrentAssessmentWithOlderRetainedDataInterruptsRecovery(string signal, string quality)
    {
        var engine = Open();
        Send(engine, 99, Sample(99, "bad", samples: 1));
        Send(engine, 100, Sample(100, "good"));
        Send(engine, 101, Sample(1, signal, coverage: quality));
        var view = Read(Open(), 102);
        var issue = Assert.Single(view.Issues);
        Assert.Null(issue.FirstRecoveryAt);
        Assert.Equal(At(100), issue.LastObservedAt);
        Assert.False(view.Complete);
        Send(engine, 102, Sample(101, "good"));
        Assert.Null(Assert.Single(Read(engine, 102).Issues).FirstRecoveryAt);
        Send(engine, 104, Sample(104, "good"));
        Assert.Equal(At(104), Assert.Single(Read(engine, 104).Issues).FirstRecoveryAt);
    }

    [Fact]
    public void RepeatedFailedAcquisitionsWithIdenticalRetainedDataAdvanceInterruptionWatermark()
    {
        var engine = Open();
        Send(engine, 1, Sample(1, "bad", samples: 1));
        Send(engine, 10, Sample(0, "unknown", coverage: "unavailable"));
        Send(engine, 20, Sample(0, "unknown", coverage: "unavailable"));
        engine = Open();
        Send(engine, 21, Sample(15, "good", samples: 1));
        Assert.Equal("unavailable", Assert.Single(Read(engine, 21).Issues).Coverage);
    }
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
