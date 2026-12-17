using System.Text.Json;
using HomeOps.Api.History;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ActivityContextTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    [Theory]
    [InlineData("", 24)]
    [InlineData("window=7d", 168)]
    [InlineData("since=2026-12-01T11:00:00Z", 1)]
    [InlineData("start=2026-12-01T11:00:00%2B01:00&end=2026-12-01T11:00:00Z", 1)]
    [InlineData("since=2026-12-01T11:00:00", 0)]
    [InlineData("since=2026-10-01T12:00:00Z", 0)]
    [InlineData("since=2026-12-02T12:00:00Z", 0)]
    [InlineData("window=24h&window=7d", 0)]
    [InlineData("window=24h&since=2026-12-01T11:00:00Z", 0)]
    public void QueryUsesExplicitUtcBounds(string query, int hours)
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString("?" + query);
        Assert.Equal(hours > 0, ActivityContext.Window(request.Query, Now, out var from, out var to));
        if (hours > 0) Assert.Equal(TimeSpan.FromHours(hours), to - from);
    }

    [Fact]
    public async Task ReplayedCleaningRecordUpgradesSameRunAfterRestartAndDock()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            ActivityRecorder Load() => new(directory.FullName, NullLogger<ActivityRecorder>.Instance);
            var recorder = Load();
            var first = Now.AddMinutes(-20);
            await recorder.RecordAsync(new("cleaning", first, "cleaning", 50, 1), default);
            recorder = Load();
            await recorder.RecordAsync(new("cleaning", first.AddMinutes(2), "cleaning", 170, 5), default);
            await recorder.RecordAsync(new("cleaning", Now.AddMinutes(-4), "returning", 900, 20), default);
            await recorder.RecordAsync(new("cleaning", Now.AddMinutes(-3), "docked"), default);
            JsonElement Read() => Json(recorder.Read("cleaning", first.AddMinutes(-2), Now, Now)).GetProperty("runs")[0];
            var before = Read();
            Assert.Contains("incomplete", before.ToString());
            Assert.DoesNotContain("completed", before.ToString());
            var record = new ActivitySample("cleaning", Now, "completed", 948, 21,
                StartedAt: first.AddSeconds(-50), FinishedAt: Now.AddMinutes(-5));
            await recorder.RecordAsync(record, default);
            recorder = Load();
            await recorder.RecordAsync(record, default);
            var after = Read();
            Assert.Equal(before.GetProperty("id").GetGuid(), after.GetProperty("id").GetGuid());
            Assert.Equal(21, after.GetProperty("metrics").GetProperty("areaM2").GetDouble());
            Assert.Equal(new[] { "started", "completed", "returning", "docked" },
                after.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()));
            Assert.Single(Json(recorder.Read("cleaning", first.AddMinutes(-2), Now, Now))
                .GetProperty("runs").EnumerateArray());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void IdleAndMissingEvidenceCannotCompletePrintAndBoundariesDoNotRepeatEvents()
    {
        var log = new ActivityLog();
        log.Observe(new("print", Now, "printing", 42, LocalName: "secret/file",
            MaterialTypes: ["PLA", "secret"], MaterialColors: ["#012345", "secret"]));
        log.Observe(new("print", Now.AddSeconds(3), "unknown"));
        Assert.Null(Assert.Single(log.Runs).End);
        log.Observe(new("print", Now.AddMinutes(1), "idle"));
        log.Observe(new("print", Now.AddMinutes(2), "completed"));
        Assert.Equal("incomplete", Assert.Single(log.Runs).Outcome);
        var first = Json(ActivityContext.Project(log, Now, Now.AddMinutes(1), Now.AddMinutes(3)));
        Assert.DoesNotContain("secret", first.ToString());
        Assert.Contains("PLA", first.ToString());
        Assert.Single(first.GetProperty("runs")[0].GetProperty("events").EnumerateArray());
        var next = Json(ActivityContext.Project(log, Now.AddMinutes(1), Now.AddMinutes(2), Now.AddMinutes(3)));
        Assert.Equal("incomplete", next.GetProperty("counts")[0].GetProperty("type").GetString());
        Assert.Equal(1, next.GetProperty("inactiveSamples").GetInt32());
    }

    [Fact]
    public void CounterResetSeparatesJobsAndRetainedTerminalStateDoesNotCreateAnother()
    {
        var log = new ActivityLog();
        log.Observe(new("print", Now, "printing", 420));
        log.Observe(new("print", Now.AddMinutes(1), "printing", 20));
        log.Observe(new("print", Now.AddMinutes(2), "failed", 80));
        log.Observe(new("print", Now.AddMinutes(3), "failed", 80));
        Assert.Equal(new[] { "incomplete", "failed" }, log.Runs.Select(r => r.Outcome));
    }

    [Fact]
    public void UnrelatedStickyCompletionCannotResolveAnOldUnidentifiedRun()
    {
        var log = new ActivityLog();
        log.Observe(new("print", Now, "printing"));
        log.Observe(new("print", Now.AddHours(2), "completed"));
        Assert.Equal("incomplete", Assert.Single(log.Runs).Outcome);
    }

    [Fact]
    public void ErrorTransitionIsInferredUntilDeviceRecordArrives()
    {
        var log = new ActivityLog();
        log.Observe(new("cleaning", Now, "cleaning"));
        log.Observe(new("cleaning", Now.AddMinutes(2), "interrupted", Inferred: true));
        var end = Now.AddHours(1);
        JsonElement Outcome() => Json(ActivityContext.Project(log, Now, end, end))
            .GetProperty("runs")[0].GetProperty("events")[1].GetProperty("evidence");
        Assert.Equal("inferred", Outcome().GetString());
        log.Observe(new("cleaning", end, "interrupted", StartedAt: Now, FinishedAt: Now.AddMinutes(2)));
        Assert.Equal("confirmed", Outcome().GetString());
    }

    [Fact]
    public void DigitalCountsExcludeRawFieldsAndUnlistedTypes()
    {
        var item = new OperationsEvent("secret", "services", "secret", "serviceRestarted",
            Now, Now, "info", "secret", "event");
        var result = Json(ActivityContext.Digital([item, item with { Type = "secret" }]));
        Assert.DoesNotContain("secret", result.ToString());
        Assert.Single(result.GetProperty("counts").EnumerateArray());
    }
}
