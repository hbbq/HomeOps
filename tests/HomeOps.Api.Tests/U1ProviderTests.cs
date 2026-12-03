using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class U1ProviderTests
{
    private static readonly byte[] Png =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aVxkAAAAASUVORK5CYII=");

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
        Assert.Equal("Calibrating flow on head 3", flow.Activity);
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
        Assert.Single(fixture.Transport.Requests.Where(path => path.StartsWith("/server/files/gcodes/", StringComparison.Ordinal)));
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
        Assert.Equal(2, fixture.Transport.Requests.Count(path => path.StartsWith("/server/files/gcodes/", StringComparison.Ordinal)));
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
        Assert.DoesNotContain(fixture.Transport.Requests, path => path.StartsWith("/server/files/gcodes/", StringComparison.Ordinal));

        fixture.Transport.ThumbnailPath = ".thumbs/widgets/case-96x96.png";
        fixture.Transport.MediaStatus = HttpStatusCode.Redirect;
        await fixture.Read("cancelled");
        var badMedia = await fixture.Read("printing", layer: 1);
        Assert.Equal("printing", badMedia.State);
        Assert.Null(badMedia.ThumbnailUrl);
        Assert.NotNull(badMedia.Estimates.SlicerDuration);
        Assert.Single(fixture.Transport.Requests.Where(path => path.StartsWith("/server/files/gcodes/", StringComparison.Ordinal)));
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
        internal readonly TestClock Clock = new();
        internal readonly FakeMoonraker Transport = new();
        internal readonly U1Options Options = new() { Enabled = true, Origin = "http://printer.example:7125" };
        internal readonly U1OperationsSource Source;
        private int _eventTime = 500;

        internal Fixture()
        {
            Source = new(Transport, Microsoft.Extensions.Options.Options.Create(new OperationsOptions { SnapmakerU1 = Options }),
                Clock, new ProvisionalU1Estimator(), new U1ThumbnailCache(Clock));
        }

        internal async Task<U1Telemetry> Read(string state, int? layer = null, int action = 0, double duration = 10,
            long position = 100, int advanceSeconds = 5, int? eventTime = null, string? file = null, bool missingLayers = false)
        {
            Set(state, layer, action, duration, position, advanceSeconds, eventTime, file, missingLayers);
            return Assert.IsType<U1Telemetry>((await Source.ReadAsync(default)).Data);
        }

        internal void Set(string state, int? layer = null, int action = 0, double duration = 10,
            long position = 100, int advanceSeconds = 5, int? eventTime = null, string? file = null, bool missingLayers = false)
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
                        print_task_config = new { auto_bed_leveling = true, flow_calibrate = true,
                            flow_calib_extruders = new[] { true, false, true, false }, shaper_calibrate = false },
                        bed_mesh = new { progress = new { total_points = 20, current_point = 5,
                            preheat_total_duration = 60, preheat_remaining_time = 30 } },
                        pause_resume = new { is_paused = state == "paused" },
                        toolhead = new { extruder = "extruder" },
                        webhooks = new { state = "ready" },
                        gcode_move = new { speed_factor = 1 },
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
        internal string? File { get; set; }
        internal string ThumbnailPath { get; set; } = ".thumbs/widgets/case-96x96.png";
        internal int Modified { get; set; } = 1;
        internal bool Fault { get; set; }
        internal HttpStatusCode MetadataStatus { get; set; } = HttpStatusCode.OK;
        internal HttpStatusCode MediaStatus { get; set; } = HttpStatusCode.OK;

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

            return Task.FromResult(uri.AbsolutePath switch
            {
                "/printer/objects/list" => JsonResponse(new
                {
                    result = new { objects = new[] { "print_stats", "virtual_sdcard", "display_status",
                        "machine_state_manager", "print_task_config", "bed_mesh", "gcode_move", "toolhead",
                        "pause_resume", "webhooks", "extruder", "filament_detect" } }
                }),
                "/printer/objects/query" => JsonResponse(Status),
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
