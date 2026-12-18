using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomeOps.Api.History;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class U1ProviderTests
{
    private static readonly byte[] Png =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aVxkAAAAASUVORK5CYII=");
    private const string EtaPlan = "M73 P0 R16\nSM_PRINT_FLOW_CALIBRATE EXTRUDER=0\nSM_PRINT_FLOW_CALIBRATE EXTRUDER=1\n" +
        "SM_PRINT_FLOW_CALIBRATE EXTRUDER=2\nSM_PRINT_FLOW_CALIBRATE EXTRUDER=3\nM73 P3 R16\n" +
        "SET_PRINT_STATS_INFO CURRENT_LAYER=1\nM73 P50 R8\n; end of model\nPRINT_END\nM73 P100 R0\n;";

    [Theory]
    [InlineData(false, false, true, null, 1275)]
    [InlineData(true, false, true, null, 1485)]
    [InlineData(true, false, false, null, null)]
    [InlineData(false, true, true, null, null)]
    [InlineData(false, true, true, 60, 1335)]
    public async Task PreparationReplacesModeledStartupAndRequiresApplicableCalibrationEvidence(
        bool flow, bool bed, bool hasRouting, int? bedAllowance, int? expected)
    {
        var fixture = new Fixture(fullEstimator: true);
        fixture.Options.BedLevelingPreparationSeconds = bedAllowance;
        fixture.Transport.Plan = Encoding.UTF8.GetBytes(EtaPlan.PadRight(10_000));
        var config = new { flow_calibrate = flow, auto_bed_leveling = bed, shaper_calibrate = false,
            flow_calib_extruders = new[] { true, true, true, true }, extruders_used = new[] { false, false, true, false },
            auto_replenish_filament = true, extruders_replenished = hasRouting ? new[] { 0, 1, 2, 3 } : null };
        var prep = await fixture.Read("printing", layer: 0, duration: 10, position: 15, config: config);
        Assert.Null(prep.SelectedCalibration?.FlowTools);
        Assert.Equal(expected, prep.Estimates.TotalJobRemaining?.Value);
        Assert.Equal(970, prep.Estimates.PrintRemaining?.Value);
        Assert.Equal(expected is null, prep.Estimates.CompletionTime is null);
        Assert.Equal(expected is null, prep.Estimates.Uncertainty is not null);
    }

    [Fact]
    public async Task VerifiedCursorOwnsModelEtaThroughPauseResumeAndFinalization()
    {
        var fixture = new Fixture(fullEstimator: true);
        fixture.Transport.Plan = Encoding.UTF8.GetBytes(EtaPlan.PadRight(10_000));
        var end = EtaPlan.IndexOf("PRINT_END", StringComparison.Ordinal);
        var model = await fixture.Read("printing", layer: 4, duration: 500, position: end - 1);
        Assert.Equal(500, model.Estimates.JobElapsed?.Value);
        Assert.Equal("printerTotalDuration", model.Estimates.JobElapsed?.Source);
        Assert.Equal(model.Estimates.TotalJobRemaining?.ObservedAt, model.Estimates.JobElapsed?.ObservedAt);
        Assert.Equal(500, model.Estimates.TotalJobRemaining?.Value);
        Assert.Equal("m73FileCheckpoint", model.Estimates.TotalJobRemaining?.Source);
        var pause = await fixture.Read("paused", layer: 4, duration: 502, position: end - 1);
        Assert.Equal(500, pause.Estimates.PrintRemaining?.Value);
        Assert.Null(pause.Estimates.CompletionTime);
        var fast = await fixture.Read("printing", layer: 4, duration: 506, position: end - 1, speed: 1.2);
        Assert.Null(fast.Estimates.PrintRemaining);
        var resume = await fixture.Read("printing", layer: 4, duration: 510, position: end - 1);
        Assert.Equal(500, resume.Estimates.TotalJobRemaining?.Value);
        var finishing = await fixture.Read("printing", layer: 9, duration: 800, position: end);
        Assert.Equal("finalizing", finishing.State);
        Assert.Null(finishing.Estimates.CompletionTime);
        Assert.Null(finishing.Estimates.PrintRemaining);
        var complete = await fixture.Read("complete", layer: 10, duration: 815, position: 10_000);
        Assert.Equal("completed", complete.State);
        Assert.Null(complete.Estimates.TotalJobRemaining);
        Assert.Equal(2, fixture.Transport.Requests.Count(path => path.StartsWith("/server/files/metadata", StringComparison.Ordinal)));
        Assert.Single(fixture.Transport.Requests.Where(path => path == "/server/files/gcodes/widgets/case.gcode"));
    }

    [Fact]
    public async Task DisabledAndMisconfiguredSourcesMakeNoRequests()
    {
        var fixture = new Fixture();
        fixture.Options.Enabled = false;
        Assert.True((await fixture.Source.ReadAsync(default)).NotConfigured);
        fixture.Options.Enabled = true;
        fixture.Options.Origin = "http://host.example:7125/base";
        Assert.True((await fixture.Source.ReadAsync(default)).NotConfigured);
        Assert.Empty(fixture.Transport.Requests);
    }

    [Fact]
    public async Task PrinterHistoryReconcilesAJobAcrossNewSourceInstances()
    {
        var directory = Directory.CreateTempSubdirectory("homeops-u1-");
        try
        {
            var history = new ActivityRecorder(directory.FullName, NullLogger<ActivityRecorder>.Instance);
            var fixture = new Fixture(history: history);
            var started = fixture.Clock.GetUtcNow();
            await fixture.Read("printing", layer: 1, duration: 5);

            var restarted = new Fixture(history: new ActivityRecorder(directory.FullName, NullLogger<ActivityRecorder>.Instance));
            restarted.Transport.History = new
            {
                result = new
                {
                    jobs = new[]
                    {
                        new
                        {
                            status = "completed", filename = "widgets/case.gcode",
                            start_time = started.ToUnixTimeSeconds(),
                            end_time = started.AddSeconds(12).ToUnixTimeSeconds(),
                            total_duration = 12, filament_used = 34.5
                        }
                    }
                }
            };
            await restarted.Read("standby", advanceSeconds: 20);
            await restarted.Read("standby", advanceSeconds: 65);

            var log = JsonSerializer.Deserialize<ActivityLog>(
                await File.ReadAllTextAsync(Path.Combine(directory.FullName, "print-history-v1.json")));
            var run = Assert.Single(Assert.IsType<ActivityLog>(log).Runs);
            Assert.Equal("completed", run.Outcome);
            Assert.Equal(started, run.StartedAt);
            Assert.Equal(started.AddSeconds(12), run.End);
            Assert.Equal(34.5, run.FilamentMm);
            Assert.All(restarted.Transport.Requests.Where(path => path.StartsWith("/server/history/")),
                path => Assert.Equal("/server/history/list?limit=16&order=desc", path));
            Assert.Equal(2, restarted.Transport.Requests.Count(path => path.StartsWith("/server/history/")));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LifecycleKeepsObservedStagesSeparateFromSelectedOptionsAndSlicerPlan()
    {
        var fixture = new Fixture();
        var idle = await fixture.Read("standby");
        Assert.Equal("idle", idle.State);
        Assert.Null(idle.RunId);
        Assert.Equal(25, fixture.Source.IntervalSeconds);
        Assert.Equal(2, fixture.Transport.Requests.Count);
        Assert.Equal("parked", idle.Tools[0].State);
        Assert.Equal(1, idle.LogicalTool);
        Assert.Equal("PLA", idle.Tools[0].Material);
        Assert.Equal("#34AB12", idle.Tools[0].Color);

        var preparation = await fixture.Read("printing", layer: 0, action: 257);
        Assert.Equal("preparing", preparation.State);
        Assert.Equal("case.gcode", preparation.JobName);
        Assert.Equal("Bed soak", preparation.PreparationProgressBasis);
        Assert.Equal(.5, preparation.PreparationProgress);
        Assert.True(preparation.SelectedCalibration?.BedLeveling);
        Assert.True(preparation.SelectedCalibration?.Flow);
        Assert.Null(preparation.Estimates.PreparationElapsed);
        Assert.Null(preparation.Estimates.PrintRemaining);
        Assert.Null(preparation.Estimates.CompletionTime);
        Assert.Equal(5, fixture.Source.IntervalSeconds);
        Assert.Equal(1, preparation.ConsecutiveActiveObservations);
        Assert.NotNull(preparation.ThumbnailUrl);
        Assert.Contains("/server/files/gcodes/.thumbs/widgets/case-96x96.png", fixture.Transport.Requests);

        var mesh = await fixture.Read("printing", layer: 0, action: 256);
        Assert.Equal("Mesh probe points", mesh.PreparationProgressBasis);
        Assert.Equal(.25, mesh.PreparationProgress);
        Assert.Equal(5, mesh.Estimates.PreparationElapsed?.Value);
        Assert.Equal(2, mesh.ConsecutiveActiveObservations);
        var flow = await fixture.Read("printing", layer: 0, action: 322);
        Assert.Equal("Calibrating flow on T3", flow.Activity);
        Assert.Null(flow.PreparationProgress);

        var printing = await fixture.Read("printing", layer: 5, action: 0);
        Assert.Equal(preparation.RunId, printing.RunId);
        Assert.Equal("printing", printing.State);
        Assert.Equal("slicerDisplay", printing.Estimates.ModelProgress?.Source);
        Assert.Equal("slicerPlan", printing.Estimates.PrintRemaining?.Scope);
        Assert.Equal(640, printing.Estimates.PrintRemaining?.Value);
        Assert.Null(printing.Estimates.TotalJobRemaining);
        Assert.Null(printing.Estimates.CompletionTime);
        Assert.Equal(preparation.Estimates.SlicerDuration?.ObservedAt, printing.Estimates.SlicerDuration?.ObservedAt);
        Assert.Equal(10, printing.Estimates.PreparationElapsed?.Value);
        Assert.Equal("active", printing.Tools[0].State);

        var pause = await fixture.Read("paused", layer: 5);
        Assert.Equal("paused", pause.State);
        Assert.Equal(preparation.RunId, pause.RunId);
        Assert.Null(pause.Estimates.PrintRemaining);

        var finalizing = await fixture.Read("printing", layer: 10, action: 135);
        Assert.Equal("finalizing", finalizing.State);
        Assert.Null(finalizing.Estimates.PrintRemaining);
        Assert.Equal("paused", (await fixture.Read("paused", layer: 10)).State);
        Assert.Equal("finalizing", (await fixture.Read("printing", layer: 10)).State);

        var complete = await fixture.Read("complete", layer: 10, duration: 100);
        Assert.Equal("completed", complete.State);
        Assert.Equal(preparation.RunId, complete.RunId);
        Assert.Equal(100, complete.Estimates.JobElapsed?.Value);
        Assert.Equal(complete.ObservedAt, complete.TerminalAt);
        var reset = await fixture.Read("standby", duration: 0);
        Assert.Equal(complete.TerminalAt, reset.TerminalAt);
        Assert.Equal(complete.Estimates.JobElapsed, reset.Estimates.JobElapsed);
        Assert.Equal(complete.Layer, reset.Layer);

        for (var i = 0; i < 7; i++)
            reset = await fixture.Read("standby", advanceSeconds: 30, duration: 0);
        Assert.Equal("idle", reset.State);
        Assert.Null(reset.RunId);
        Assert.Single(fixture.Transport.Requests.Where(path => path.StartsWith("/server/files/metadata", StringComparison.Ordinal)));
        Assert.Single(fixture.Transport.Requests.Where(path => path.EndsWith(".png", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DefaultFlowMaskDoesNotIdentifySelectedHeadsAndActionsStayWithTheirJob()
    {
        var fixture = new Fixture();
        var defaultMask = new[] { true, true, true, true };
        var used = new[] { false, false, true, false };
        var noFlow = new { flow_calibrate = false, flow_calib_extruders = defaultMask, extruders_used = used };
        var flow = new { flow_calibrate = true, flow_calib_extruders = defaultMask,
            extruders_used = used, extruder_map_table = new[] { 2, 1, 2, 3 } };

        var control = await fixture.Read("printing", layer: 0, config: noFlow);
        Assert.False(control.SelectedCalibration?.Flow);
        Assert.Null(control.SelectedCalibration?.FlowTools);
        Assert.Empty(control.ObservedFlowCalibrationHeads);
        await fixture.Read("complete", config: noFlow);

        var preparing = await fixture.Read("printing", layer: 0, action: 136, config: flow);
        Assert.True(preparing.SelectedCalibration?.Flow);
        Assert.Null(preparing.SelectedCalibration?.FlowTools);
        Assert.Empty(preparing.ObservedFlowCalibrationHeads);

        var calibration = await fixture.Read("printing", layer: 0, action: 322, config: flow);
        Assert.Equal("Calibrating flow on T3", calibration.Activity);
        Assert.Null(calibration.SelectedCalibration?.FlowTools);
        Assert.Equal(new[] { 3 }, calibration.ObservedFlowCalibrationHeads);
        await fixture.Read("printing", layer: 0, action: 322, config: flow);

        var priming = await fixture.Read("printing", layer: 0, action: 134, config: flow);
        Assert.Equal("Priming nozzle", priming.Activity);
        Assert.Equal(new[] { 3 }, priming.ObservedFlowCalibrationHeads);
        var printing = await fixture.Read("printing", layer: 1, config: flow);
        Assert.Equal("printing", printing.State);
        Assert.Equal(new[] { 3 }, printing.ObservedFlowCalibrationHeads);
        await fixture.Read("complete", layer: 10, config: noFlow);

        var next = await fixture.Read("printing", layer: 0, config: noFlow);
        Assert.False(next.SelectedCalibration?.Flow);
        Assert.Empty(next.ObservedFlowCalibrationHeads);
    }

    [Fact]
    public async Task CompleteSubsetIsReportedAndAnAmbiguousEnabledMaskWithdrawsIt()
    {
        var fixture = new Fixture();
        var explicitMask = new[] { true, false, true, false };
        var selection = await fixture.Read("printing", layer: 0);
        Assert.Equal(explicitMask.Select(selected => (bool?)selected), selection.SelectedCalibration?.FlowTools);
        Assert.Empty(selection.ObservedFlowCalibrationHeads);

        foreach (var mask in new object?[] { null, new[] { true, false, true },
                     new bool?[] { true, false, true, null }, new[] { false, false, false, false },
                     new[] { true, true, true, true } })
        {
            var sample = await fixture.Read("printing", layer: 0, action: 323,
                config: new { flow_calibrate = true, flow_calib_extruders = mask });
            Assert.True(sample.SelectedCalibration?.Flow);
            Assert.Null(sample.SelectedCalibration?.FlowTools);
            Assert.Equal(new[] { 4 }, sample.ObservedFlowCalibrationHeads);
        }
    }

    [Theory]
    [InlineData("cancelled", "cancelled")]
    [InlineData("error", "error")]
    public async Task OnlyAnObservedRunCanPublishATerminalOutcome(string raw, string normalized)
    {
        var fixture = new Fixture();
        Assert.Null((await fixture.Read(raw)).RunId);

        var printing = await fixture.Read("printing", layer: 4);
        await fixture.Read("paused", layer: 4);
        var terminal = await fixture.Read(raw, layer: 4);
        Assert.Equal(normalized, terminal.State);
        Assert.Equal(printing.RunId, terminal.RunId);
        Assert.NotNull(terminal.TerminalAt);
        if (raw == "error") Assert.NotEmpty(terminal.Warnings);
    }

    [Fact]
    public async Task ExportsOnlyConfirmedCompletedRunsAndRetainsPreviewAcrossRestart()
    {
        var directory = Directory.CreateTempSubdirectory("homeops-u1-");
        try
        {
            var clock = new TestClock();
            var previews = new U1PrintPreviews(directory.FullName, clock, NullLogger<U1PrintPreviews>.Instance);
            var fixture = new Fixture(previews: previews, clock: clock);
            await fixture.Read("complete");
            Assert.Empty(previews.List());
            await fixture.Read("printing", layer: 1);
            await fixture.Read("cancelled");
            Assert.Empty(previews.List());

            var printing = await fixture.Read("printing", layer: 1);
            var finished = await fixture.Read("complete", layer: 10);
            await fixture.Read("complete", layer: 10);
            var reopened = new U1PrintPreviews(directory.FullName, clock, NullLogger<U1PrintPreviews>.Instance);
            var metadata = Assert.Single(reopened.List());
            Assert.Equal(printing.RunId, metadata.Id);
            Assert.Equal(finished.TerminalAt, metadata.FinishedAt);
            Assert.Equal(1, metadata.Width);
            Assert.Equal(1, metadata.Height);
            Assert.Equal(Png, reopened.Find(metadata.Id));
            Assert.Null(reopened.Find("../ignored"));
            clock.Advance(31 * 86400);
            Assert.Empty(reopened.List());
            Assert.Null(reopened.Find(metadata.Id));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void PrintPreviewRequestRequiresDirectNonBrowserLoopback()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Host = new("127.0.0.1", 54110);
        Assert.False(OverviewEndpoints.PreviewRequestAllowed(context));
        context.Request.Headers["X-BQ-Preview"] = "1";
        Assert.True(OverviewEndpoints.PreviewRequestAllowed(context));
        context.Request.Headers["Sec-Fetch-Site"] = "same-origin";
        Assert.False(OverviewEndpoints.PreviewRequestAllowed(context));
        context.Request.Headers.Remove("Sec-Fetch-Site");
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.False(OverviewEndpoints.PreviewRequestAllowed(context));
        context.Request.Headers.Remove("X-Forwarded-For");
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        Assert.False(OverviewEndpoints.PreviewRequestAllowed(context));
    }

    [Fact]
    public async Task ASecondRunRevalidatesMetadataAndOnlyReusesMatchingMedia()
    {
        var fixture = new Fixture();
        var first = await fixture.Read("printing", layer: 1, duration: 5, position: 100);
        await fixture.Read("complete");

        var repeat = await fixture.Read("printing", layer: 1, duration: 1, position: 10);
        Assert.NotEqual(first.RunId, repeat.RunId);
        Assert.Equal(first.ThumbnailUrl, repeat.ThumbnailUrl);

        fixture.Transport.Modified++;
        // A counter reset can expose a same-file restart between active polls.
        await fixture.Read("printing", layer: 5, duration: 30, position: 8_000);
        var replacement = await fixture.Read("printing", layer: 0, duration: 0, position: 0);
        Assert.NotEqual(repeat.RunId, replacement.RunId);
        Assert.NotEqual(first.ThumbnailUrl, replacement.ThumbnailUrl);
        Assert.Equal(3, fixture.Transport.Requests.Count(path => path.StartsWith("/server/files/metadata", StringComparison.Ordinal)));
        Assert.Equal(2, fixture.Transport.Requests.Count(path => path.EndsWith(".png", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ShortOutageRecoversAndResetOrExtendedGapSplitsIdentity()
    {
        var fixture = new Fixture();
        using var collector = new OperationsCollector([fixture.Source], fixture.Clock, NullLogger<OperationsCollector>.Instance);
        fixture.Set("printing", layer: 5);
        await collector.RefreshAsync(fixture.Source, default);
        fixture.Set("paused", layer: 5);
        await collector.RefreshAsync(fixture.Source, default);
        var before = Assert.IsType<U1Telemetry>(collector.Snapshot().Sources[fixture.Source.Key].Data);

        fixture.Clock.Advance(5);
        fixture.Transport.Fault = true;
        await collector.RefreshAsync(fixture.Source, default);
        var outage = collector.Snapshot().Sources[fixture.Source.Key];
        Assert.Equal("offline", outage.Availability);
        Assert.Equal(before.ObservedAt, outage.LastObservationAt);
        Assert.Equal(before.RunId, Assert.IsType<U1Telemetry>(outage.Data).RunId);
        Assert.Equal(10, fixture.Source.IntervalSeconds);

        fixture.Transport.Fault = false;
        fixture.Set("printing", layer: 5, duration: 40);
        await collector.RefreshAsync(fixture.Source, default);
        var recovery = collector.Snapshot().Sources[fixture.Source.Key];
        Assert.Equal("online", recovery.Availability);
        var recovered = Assert.IsType<U1Telemetry>(recovery.Data);
        Assert.Equal(before.RunId, recovered.RunId);
        Assert.Equal(2, recovered.ConsecutiveActiveObservations);

        var reset = await fixture.Read("printing", layer: 0, eventTime: 1);
        Assert.NotEqual(recovered.RunId, reset.RunId);
        var later = await fixture.Read("printing", layer: 0, advanceSeconds: 90);
        Assert.NotEqual(reset.RunId, later.RunId);
    }

    [Fact]
    public async Task RepeatedSourceSamplesCanBeReachableYetStale()
    {
        var fixture = new Fixture();
        using var collector = new OperationsCollector([fixture.Source], fixture.Clock, NullLogger<OperationsCollector>.Instance);
        fixture.Set("printing", layer: 5, eventTime: 10);
        await collector.RefreshAsync(fixture.Source, default);
        var first = collector.Snapshot().Sources[fixture.Source.Key];
        fixture.Set("printing", layer: 5, eventTime: 10, advanceSeconds: 60);
        await collector.RefreshAsync(fixture.Source, default);
        var repeat = collector.Snapshot().Sources[fixture.Source.Key];
        Assert.Equal("online", repeat.Availability);
        Assert.Equal("stale", repeat.Freshness);
        Assert.Equal(first.LastObservationAt, repeat.LastObservationAt);
        Assert.True(repeat.LastSuccessAt > first.LastSuccessAt);
    }

    [Fact]
    public async Task MissingOptionalDataAndUnknownMachineActionKeepTelemetryAvailable()
    {
        var fixture = new Fixture();
        fixture.Transport.MetadataStatus = HttpStatusCode.NotFound;
        var longName = "widgets/" + new string('a', 200) + " 50% #2.gcode";
        var first = await fixture.Read("printing", file: longName, action: 912, missingLayers: true);
        Assert.Equal("unknown", first.State);
        Assert.Equal("Machine action 912", first.Activity);
        Assert.Equal(180, first.JobName?.Length);
        Assert.NotNull(first.RunId);
        Assert.Null(first.Layer);
        Assert.Null(first.TotalLayers);
        Assert.Null(first.ThumbnailUrl);
        Assert.Null(first.Estimates.SlicerDuration);
        Assert.Null(first.Estimates.PrintRemaining);

        var later = await fixture.Read("printing", file: longName, layer: 3);
        Assert.Equal(first.RunId, later.RunId);
        Assert.Equal("printing", later.State);
        Assert.Single(fixture.Transport.Requests.Where(path => path.StartsWith("/server/files/metadata", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MediaFailuresDoNotInvalidateStatusOrFollowMetadataPaths()
    {
        var fixture = new Fixture();
        fixture.Transport.ThumbnailPath = ".thumbs/../widgets/case-96x96.png";
        var malicious = await fixture.Read("printing", layer: 0);
        Assert.NotNull(malicious.Estimates.SlicerDuration);
        Assert.Null(malicious.ThumbnailUrl);
        Assert.DoesNotContain(fixture.Transport.Requests, path => path.EndsWith(".png", StringComparison.Ordinal));

        fixture.Transport.ThumbnailPath = ".thumbs/widgets/case-96x96.png";
        fixture.Transport.MediaStatus = HttpStatusCode.Redirect;
        await fixture.Read("cancelled");
        var badMedia = await fixture.Read("printing", layer: 1);
        Assert.Equal("printing", badMedia.State);
        Assert.Null(badMedia.ThumbnailUrl);
        Assert.NotNull(badMedia.Estimates.SlicerDuration);
        Assert.Single(fixture.Transport.Requests.Where(path => path.EndsWith(".png", StringComparison.Ordinal)));
    }

    [Fact]
    public void ThumbnailCacheRejectsInvalidImagesAndExpiresOpaqueKeys()
    {
        var clock = new TestClock();
        var cache = new U1ThumbnailCache(clock);
        var identity = new U1ThumbnailIdentity("case.gcode", 10_000, 1, null, ".thumbs/case.png", null);
        Assert.Null(cache.Store(identity, Encoding.UTF8.GetBytes("<svg/>")));
        Assert.Null(cache.Store(identity, Png[..^3]));
        var hugeDimensions = (byte[])Png.Clone();
        hugeDimensions[16] = 1;
        Assert.Null(cache.Store(identity, hugeDimensions));

        var token = Assert.IsType<string>(cache.Store(identity, Png));
        Assert.Equal("image/png", cache.Get(token)?.ContentType);
        Assert.Equal(Png, cache.Get(token)?.Content);
        Assert.Null(cache.Get(token + "?other"));
        Assert.Null(cache.Get(token.ToUpperInvariant()));
        clock.Advance(601);
        Assert.Null(cache.Use(identity));
        Assert.Null(cache.Get(token));
    }

    [Fact]
    public void EstimatorWithholdsForecastWithFallbackProgressOrSpeedOverrides()
    {
        var start = DateTimeOffset.UtcNow;
        var input = new U1EstimationInput(start, "printing", true, 100, null, 1_000,
            start.AddMinutes(-3), "SnapmakerOrca", .5, .5, 6, 10, 1);
        var estimator = new ProvisionalU1Estimator();
        var fallback = estimator.Estimate(input);
        Assert.Equal("layerFraction", fallback.ModelProgress?.Source);
        Assert.Equal(.6, fallback.ModelProgress?.Value);
        Assert.Null(fallback.PrintRemaining);
        Assert.Null(estimator.Estimate(input with { DisplayProgress = .34, SpeedFactor = 1.2 }).PrintRemaining);
        Assert.Null(estimator.Estimate(input with { DisplayProgress = .34, State = "paused" }).PrintRemaining);
        Assert.Null(estimator.Estimate(input with { DisplayProgress = .34, ModelLayerSeen = false }).ModelProgress);
    }

    private sealed class Fixture
    {
        internal readonly TestClock Clock;
        internal readonly FakeMoonraker Transport = new();
        internal readonly U1Options Options = new() { Enabled = true, Origin = "http://printer.example:7125" };
        internal readonly U1OperationsSource Source;
        private int _eventTime = 500;

        internal Fixture(bool fullEstimator = false, ActivityRecorder? history = null,
            U1PrintPreviews? previews = null, TestClock? clock = null)
        {
            Clock = clock ?? new TestClock();
            var options = Microsoft.Extensions.Options.Options.Create(new OperationsOptions { SnapmakerU1 = Options });
            Source = new(Transport, options, Clock,
                fullEstimator ? new U1FullJobEstimator(options) : new ProvisionalU1Estimator(), new U1ThumbnailCache(Clock), history, previews);
        }

        internal async Task<U1Telemetry> Read(string state, int? layer = null, int action = 0, double duration = 10,
            long position = 100, int advanceSeconds = 5, int? eventTime = null, string? file = null,
            bool missingLayers = false, object? config = null, double speed = 1)
        {
            Set(state, layer, action, duration, position, advanceSeconds, eventTime, file, missingLayers, config, speed);
            return Assert.IsType<U1Telemetry>((await Source.ReadAsync(default)).Data);
        }

        internal void Set(string state, int? layer = null, int action = 0, double duration = 10,
            long position = 100, int advanceSeconds = 5, int? eventTime = null, string? file = null,
            bool missingLayers = false, object? config = null, double speed = 1)
        {
            Clock.Advance(advanceSeconds);
            _eventTime = eventTime ?? _eventTime + advanceSeconds;
            Transport.File = file ?? "widgets/case.gcode";
            Transport.Status = new
            {
                result = new
                {
                    eventtime = _eventTime,
                    status = new
                    {
                        print_stats = new { state, filename = state == "standby" ? "" : Transport.File,
                            total_duration = duration, info = missingLayers ? null : new { current_layer = layer, total_layer = 10 } },
                        virtual_sdcard = new { is_active = state == "printing", progress = .47,
                            file_position = position, file_size = 10_000 },
                        display_status = new { progress = .36 },
                        machine_state_manager = new { main_state = state is "printing" or "paused" ? 1 : 0, action_code = action },
                        print_task_config = config ?? new { auto_bed_leveling = true, flow_calibrate = true,
                            flow_calib_extruders = new[] { true, false, true, false }, shaper_calibrate = false },
                        bed_mesh = new { progress = new { total_points = 20, current_point = 5,
                            preheat_total_duration = 60, preheat_remaining_time = 30 } },
                        pause_resume = new { is_paused = state == "paused" },
                        toolhead = new { extruder = "extruder" },
                        webhooks = new { state = "ready" },
                        gcode_move = new { speed_factor = speed },
                        extruder = new { temperature = 200, target = 215, state = layer > 0 ? "ACTIVATE" : "PARKED" },
                        filament_detect = new { info = new[] { new { VENDOR = "Maker", MAIN_TYPE = "PLA", ARGB_COLOR = 0xFF34AB12u } } }
                    }
                }
            };
        }
    }

    private sealed class FakeMoonraker : HttpMessageHandler, IHttpClientFactory
    {
        internal List<string> Requests { get; } = [];
        internal object? Status { get; set; }
        internal object? History { get; set; }
        internal string? File { get; set; }
        internal string ThumbnailPath { get; set; } = ".thumbs/widgets/case-96x96.png";
        internal int Modified { get; set; } = 1;
        internal bool Fault { get; set; }
        internal HttpStatusCode MetadataStatus { get; set; } = HttpStatusCode.OK;
        internal HttpStatusCode MediaStatus { get; set; } = HttpStatusCode.OK;
        internal byte[]? Plan { get; set; }

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(U1OperationsSource.ClientName, name);
            return new(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("http://printer.example:7125", uri.GetLeftPart(UriPartial.Authority));
            Requests.Add(uri.PathAndQuery);
            if (Fault) throw new HttpRequestException("Temporary fixture connection loss");
            if (uri.AbsolutePath == "/server/files/gcodes/.thumbs/widgets/case-96x96.png")
            {
                var response = new HttpResponseMessage(MediaStatus) { Content = new ByteArrayContent(Png) };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                return Task.FromResult(response);
            }
            if (uri.AbsolutePath == "/server/files/gcodes/widgets/case.gcode")
                return Task.FromResult(Plan is { } bytes
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/octet-stream") } } }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));

            return Task.FromResult(uri.AbsolutePath switch
            {
                "/printer/objects/list" => JsonResponse(new
                {
                    result = new { objects = new[] { "print_stats", "virtual_sdcard", "display_status",
                        "machine_state_manager", "print_task_config", "bed_mesh", "gcode_move", "toolhead",
                        "pause_resume", "webhooks", "extruder", "filament_detect" } }
                }),
                "/printer/objects/query" => JsonResponse(Status),
                "/server/history/list" => History is null ? new(HttpStatusCode.NotFound) : JsonResponse(History),
                "/server/files/metadata" => JsonResponse(new
                {
                    result = new { filename = File, size = 10_000, modified = Modified, slicer = "SnapmakerOrca",
                        estimated_time = 1_000, gcode_end_byte = 9_800, layer_count = 10,
                        thumbnails = new[] { new { relative_path = ThumbnailPath, width = 96, height = 96, size = Png.Length } } }
                }, MetadataStatus),
                _ => throw new InvalidOperationException("The U1 provider used an unexpected route.")
            });
        }

        private static HttpResponseMessage JsonResponse(object? data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
