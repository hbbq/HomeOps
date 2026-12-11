using System.Net;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class PhysicalDisplayDeliveryTests
{
    private static readonly IPAddress ListenAddress = IPAddress.Parse("192.168.10.2");
    private static readonly IPAddress ReceiverAddress = IPAddress.Parse("192.168.10.3");
    private const string Host = "192.168.10.2:54119";
    private const string Origin = "http://" + Host;
    private const string Heartbeat = """
        {"documentId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","sequence":1,"viewportWidth":1920,
        "viewportHeight":1080,"documentHeight":1080,"panels":10,"failedWidgets":0}
        """;

    [Fact]
    public async Task ReceiverFitMetricsAreOptionalAndBounded()
    {
        var fixture = new Fixture();
        var tagged = Heartbeat.Replace("\"failedWidgets\":0",
            "\"failedWidgets\":0,\"fit\":{\"width\":1280,\"height\":720,\"pixelRatio\":1.5,\"scale\":0.6667}");
        Assert.Equal(204, (await fixture.Report(tagged)).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(tagged.Replace("0.6667", "0"))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(tagged.Replace("\"height\":720,", ""))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(tagged.Replace("\"width\":1280,", "\"extra\":1280,"))).Response.StatusCode);
    }

    [Fact]
    public async Task DeveloperWeatherGeometryIsOptionalScopedAndBounded()
    {
        var developer = new Fixture("developer-overview");
        var baseline = Heartbeat.Replace("\"panels\":10", "\"panels\":7");
        Assert.Equal(204, (await developer.Report(baseline)).Response.StatusCode);
        var report = baseline.Replace("\"sequence\":1", "\"sequence\":2").Replace("\"failedWidgets\":0",
            "\"failedWidgets\":0,\"developerTopbar\":{\"height\":80,\"chromiumMajor\":90,\"weatherCode\":7,\"weatherDrawable\":true}");
        Assert.Equal(204, (await developer.Report(report)).Response.StatusCode);
        Assert.Equal(new DeveloperTopbarRender(80, 90, 7, true), developer.Health.Snapshot().Render.Report!.DeveloperTopbar);
        Assert.Equal(400, (await developer.Report(report.Replace("\"weatherCode\":7", "\"weatherCode\":28"))).Response.StatusCode);
        Assert.Equal(400, (await developer.Report(report.Replace("\"height\":80", "\"height\":1081"))).Response.StatusCode);
        var c2 = new Fixture();
        Assert.Equal(400, (await c2.Report(report.Replace("\"panels\":7", "\"panels\":10"))).Response.StatusCode);
    }

    [Fact]
    public void DeliveryRequiresExplicitPrivateAddressesAndOptIn()
    {
        Assert.False(new PhysicalDisplayOptions().Enabled);
        var settings = new PhysicalDisplayOptions
        {
            ListenAddress = ListenAddress.ToString(),
            ReceiverAddress = ReceiverAddress.ToString(),
            Port = 54119,
            Profile = "overview-c2"
        };
        Assert.NotNull(settings.Network());
        Assert.NotNull(PhysicalDisplayProfile.Find(settings.Profile));
        Assert.Null(PhysicalDisplayProfile.Find("overview-d"));
        foreach (var address in new[] { "0.0.0.0", "127.0.0.1", "::", "::ffff:192.168.10.3", "192.168.10.2", "8.8.8.8" })
        {
            settings.ReceiverAddress = address;
            Assert.Null(settings.Network());
        }
    }

    [Theory]
    [InlineData(null, "disabled")]
    [InlineData("invalid-bool", "invalid-configuration")]
    [InlineData("true", "startup-failed")]
    public async Task DisabledOrUnusableListenerLeavesHomeOpsHostRunning(string? enabled, string expectedState)
    {
        var clock = new Clock();
        var health = new DisplayDeliveryHealth(clock);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PhysicalDisplay:Enabled"] = enabled,
            ["PhysicalDisplay:ListenAddress"] = ListenAddress.ToString(),
            ["PhysicalDisplay:ReceiverAddress"] = ReceiverAddress.ToString(),
            ["PhysicalDisplay:Port"] = "54119",
            ["PhysicalDisplay:Profile"] = "overview-c2"
        }).Build();

        var gateway = new PhysicalDisplayGateway(config, new EmptyWebEnvironment(),
            new([], clock, NullLogger<OperationsCollector>.Instance), health, NullLogger<PhysicalDisplayGateway>.Instance,
            new U1ThumbnailCache(clock));
        await gateway.StartAsync(CancellationToken.None);
        Assert.Equal(expectedState, health.Snapshot().Listener);
        await gateway.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AllowedRoutesServeFittedBoardAndFreshReducedFeed()
    {
        var fixture = new Fixture();
        var wrapper = await fixture.Request("/display");
        Assert.Equal(200, wrapper.Response.StatusCode);
        Assert.Contains("src=\"/operations/overview-c2\"", Body(wrapper));
        Assert.Contains("frame-src 'self'", wrapper.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal("no-store", wrapper.Response.Headers.CacheControl.ToString());

        var page = Body(await fixture.Request("/operations/overview-c2"));
        Assert.Contains("/operations/physical-display/compat.css", page);
        Assert.True(page.IndexOf("compat.js", StringComparison.Ordinal) < page.IndexOf("type=\"module\"", StringComparison.Ordinal));
        Assert.True(page.IndexOf("heartbeat.js", StringComparison.Ordinal) < page.IndexOf("type=\"module\"", StringComparison.Ordinal));

        var response = await fixture.Request("/api/operations/overview");
        Assert.Equal(200, response.Response.StatusCode);
        using var json = JsonDocument.Parse(Body(response));
        Assert.True(json.RootElement.TryGetProperty("sources", out _));
        Assert.Equal("fresh", fixture.Health.Snapshot().OverviewFeed.State);
        Assert.Equal("waiting", fixture.Health.Snapshot().ClaudeFeed.State);

        Assert.Equal(503, (await fixture.Request("/api/operations/claude-capacity")).Response.StatusCode);
        Assert.Equal("unavailable", fixture.Health.Snapshot().ClaudeFeed.State);
        Assert.Equal("fresh", fixture.Health.Snapshot().OverviewFeed.State);
    }

    [Fact]
    public async Task DeveloperOverviewHasOnlyItsOwnBoardAndReducedFeedOnTheGateway()
    {
        var fixture = new Fixture("developer-overview");
        var wrapper = await fixture.Request("/display");
        Assert.Equal(200, wrapper.Response.StatusCode);
        Assert.Contains("src=\"/operations/developer-overview\"", Body(wrapper));

        var response = await fixture.Request("/operations/developer-overview");
        Assert.Equal(200, response.Response.StatusCode);
        var page = Body(response);
        Assert.Contains("/operations/physical-display/compat.js", page);
        Assert.True(page.IndexOf("heartbeat.js", StringComparison.Ordinal) < page.IndexOf("type=\"module\"", StringComparison.Ordinal));
        Assert.Equal(200, (await fixture.Request("/operations/developer-overview/app.js")).Response.StatusCode);
        Assert.Equal(200, (await fixture.Request("/operations/developer-overview/styles.css")).Response.StatusCode);
        Assert.Equal(200, (await fixture.Request("/operations/overview/widgets-capacity-c2.js")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/operations/developer-overview/index.html")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/operations/overview-c2")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/operations/overview/main.js")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/api/operations/overview")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/api/operations/developer-overview?limit=1")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request("/api/operations/physical-displays")).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request("/api/operations/developer-overview", peer: ListenAddress)).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request("/api/operations/developer-overview", forwarded: true)).Response.StatusCode);
        Assert.Equal(405, (await fixture.Request("/api/operations/developer-overview", method: "POST")).Response.StatusCode);

        var feed = await fixture.Request("/api/operations/developer-overview");
        Assert.Equal(200, feed.Response.StatusCode);
        Assert.Equal("no-store", feed.Response.Headers.CacheControl.ToString());
        using var json = JsonDocument.Parse(Body(feed));
        Assert.False(json.RootElement.TryGetProperty("sources", out _));
        Assert.True(json.RootElement.TryGetProperty("activity", out _));
        Assert.Equal("fresh", fixture.Health.Snapshot().OverviewFeed.State);
        Assert.Equal(503, (await fixture.Request("/api/operations/claude-capacity")).Response.StatusCode);
        Assert.Equal("unavailable", fixture.Health.Snapshot().ClaudeFeed.State);

        Assert.Equal(400, (await fixture.Report(Heartbeat)).Response.StatusCode);
        Assert.Equal(204, (await fixture.Report(Heartbeat.Replace("\"panels\":10", "\"panels\":7"))).Response.StatusCode);
        Assert.Equal("fresh", fixture.Health.Snapshot().Render.State);
    }

    [Theory]
    [InlineData("developer-overview", "a", 7, 400)]
    [InlineData("developer-overview", "b", 7, 204)]
    [InlineData("developer-overview", "c", 7, 204)]
    [InlineData("developer-overview", null, 7, 400)]
    [InlineData("overview-c2", "b", 10, 400)]
    public async Task ExtraPanelIsAcceptedOnlyForAnOptedInAdditiveDeveloperLayout(
        string profile, string? layout, int baseCount, int expected)
    {
        var fixture = new Fixture(profile, layout);
        var baseline = Heartbeat.Replace("\"panels\":10", $"\"panels\":{baseCount}");
        Assert.Equal(204, (await fixture.Report(baseline)).Response.StatusCode);
        var additive = Heartbeat.Replace("\"sequence\":1", "\"sequence\":2")
            .Replace("\"panels\":10", $"\"panels\":{baseCount + 1}");
        Assert.Equal(400, (await fixture.Report(additive)).Response.StatusCode);
        additive = additive.Replace("\"failedWidgets\":0", "\"failedWidgets\":0,\"contextualPanels\":1");
        Assert.Equal(expected, (await fixture.Report(additive)).Response.StatusCode);
        if (expected == 204)
        {
            Assert.Equal(baseCount + 1, fixture.Health.Snapshot().Render.Report!.Panels);
            Assert.Equal(204, (await fixture.Report(baseline.Replace("\"sequence\":1", "\"sequence\":3"))).Response.StatusCode);
            Assert.Equal("fresh", fixture.Health.Snapshot().Render.State);
        }
    }

    [Theory]
    [InlineData("developer-overview", null, 8, 1, false, 204)]
    [InlineData("developer-overview", "c", 9, 1, true, 204)]
    [InlineData("developer-overview", "c", 8, 1, true, 400)]
    [InlineData("developer-overview", "c", 9, 2, false, 400)]
    [InlineData("overview-c2", null, 11, 1, false, 400)]
    public async Task ScopedQuotaPanelIsCountedIndependentlyOfContextualPanel(
        string profile, string? layout, int panels, int quotaPanels, bool contextual, int expected)
    {
        var fixture = new Fixture(profile, layout);
        var report = Heartbeat.Replace("\"panels\":10",
            $"\"panels\":{panels},\"scopedQuotaPanels\":{quotaPanels}" + (contextual ? ",\"contextualPanels\":1" : ""));
        Assert.Equal(expected, (await fixture.Report(report)).Response.StatusCode);
    }

    [Fact]
    public async Task ContextualThumbnailRequiresAnEnabledDeveloperLayoutAndExactCachedToken()
    {
        var fixture = new Fixture("developer-overview", "a");
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGNYsOEAEDFAKAA5TghBrEKkFgAAAABJRU5ErkJggg==");
        var token = Assert.IsType<string>(fixture.Thumbnails.Store(
            new("fixture.gcode", 100, 1, null, ".thumbs/fixture.png", null), png));
        var target = U1ThumbnailCache.PathPrefix + token;
        var response = await fixture.Request(target);
        Assert.Equal(200, response.Response.StatusCode);
        Assert.Equal("image/png", response.Response.ContentType);
        Assert.Equal("same-origin", response.Response.Headers["Cross-Origin-Resource-Policy"].ToString());
        Assert.Equal(png, ((MemoryStream)response.Response.Body).ToArray());
        Assert.Equal(404, (await fixture.Request(target + "?try=1")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request(U1ThumbnailCache.PathPrefix + "A" + token[1..])).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request(U1ThumbnailCache.PathPrefix + new string('0', 32))).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request(target, peer: ListenAddress)).Response.StatusCode);
        Assert.Equal(405, (await fixture.Request(target, method: "POST")).Response.StatusCode);
        Assert.Equal(404, (await new Fixture("developer-overview").Request(target)).Response.StatusCode);
        Assert.Equal(404, (await new Fixture("overview-c2", "b").Request(target)).Response.StatusCode);
        Assert.Equal("waiting", fixture.Health.Snapshot().OverviewFeed.State);
    }

    [Theory]
    [InlineData("/api/operations/snapmaker-u1/thumbnail/0123456789abcdef0123456789abcdef")]
    [InlineData("/api/operations/roborock-s5/map/0123456789abcdef0123456789abcdef")]
    [InlineData("/operations/developer-overview")]
    [InlineData("/operations/developer-overview/index.html")]
    [InlineData("/operations/developer-overview/app.js")]
    [InlineData("/api/operations/developer-overview")]
    public void DeveloperOverviewPreviewRequiresDirectLoopback(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Host = new("localhost:54110");
        context.Connection.RemoteIpAddress = ReceiverAddress;
        Assert.False(OverviewEndpoints.OverviewRequestAllowed(context));

        context.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        Assert.True(OverviewEndpoints.OverviewRequestAllowed(context));
        context.Request.Headers["X-Forwarded-Host"] = "localhost:54110";
        Assert.False(OverviewEndpoints.OverviewRequestAllowed(context));
        context.Request.Headers.Clear();
        context.Request.Host = new("display.lan:54110");
        Assert.False(OverviewEndpoints.OverviewRequestAllowed(context));
    }

    [Fact]
    public async Task VacuumMapIsBoundedToTheExactDeveloperReceiverRoute()
    {
        var fixture = new Fixture("developer-overview", "b");
        var now = fixture.Clock.GetUtcNow();
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGNYsOEAEDFAKAA5TghBrEKkFgAAAABJRU5ErkJggg==");
        Assert.False(fixture.VacuumMaps.Store([1, 2, 3], 1, now, TimeSpan.FromMinutes(3)));
        var geometry = new RoborockMapGeometry(new(0, 0, 128, 128), new(64, 64), null, null, null);
        Assert.True(fixture.VacuumMaps.Store(png, 1, now, TimeSpan.FromMinutes(3), geometry));
        var map = Assert.IsType<RoborockMap>(fixture.VacuumMaps.Describe(1));
        Assert.Equal(now.AddMinutes(3), map.FreshUntil);
        Assert.Equal(now, fixture.VacuumMaps.Describe(2)!.FreshUntil);
        Assert.Equal(1, map.Run);
        Assert.Equal(geometry, map.Geometry);
        Assert.Null(fixture.VacuumMaps.Describe(2)!.Geometry);

        var response = await fixture.Request(map.Url);
        Assert.Equal(200, response.Response.StatusCode);
        Assert.Equal("image/png", response.Response.ContentType);
        Assert.Equal("no-store", response.Response.Headers.CacheControl.ToString());
        Assert.Equal(png, ((MemoryStream)response.Response.Body).ToArray());
        Assert.Equal(403, (await fixture.Request(map.Url, forwarded: true)).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request(map.Url, peer: ListenAddress)).Response.StatusCode);
        Assert.Equal(405, (await fixture.Request(map.Url, method: "POST")).Response.StatusCode);
        Assert.Equal(404, (await fixture.Request(map.Url + "?retry=1")).Response.StatusCode);
        Assert.Equal(404, (await new Fixture("developer-overview").Request(map.Url)).Response.StatusCode);
        Assert.Equal(404, (await new Fixture("overview-c2", "b").Request(map.Url)).Response.StatusCode);
    }

    [Theory]
    [InlineData("715", 715)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("not-a-point", null)]
    [InlineData(null, null)]
    public void DeveloperOverviewOnlyAcceptsAPositiveConfiguredTemperaturePoint(string? value, int? expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PhysicalDisplay:DeveloperOverview:OfficeTemperaturePointId"] = value
        }).Build();
        Assert.Equal(expected, PhysicalDisplayProfile.OfficeTemperaturePointId(configuration));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/health")]
    [InlineData("/swagger/index.html")]
    [InlineData("/api/operations")]
    [InlineData("/api/operations/physical-display")]
    [InlineData("/api/operations/physical-display/restart")]
    [InlineData("/api/operations/physical-displays")]
    [InlineData("/api/operations/physical-displays/default/configuration")]
    [InlineData("/admin/displays/")]
    [InlineData("/admin/displays/app.js")]
    [InlineData("/admin/smartthings/authorize")]
    [InlineData("/operations/overview-d")]
    [InlineData("/operations/developer-overview")]
    [InlineData("/operations/developer-overview/app.js")]
    [InlineData("/api/operations/developer-overview")]
    [InlineData("/operations/overview/display.html")]
    [InlineData("/operations/physical-display/index.html")]
    [InlineData("/operations/hybrid/main.js")]
    [InlineData("/display?profile=overview-d")]
    [InlineData("/%64isplay")]
    [InlineData("/a/../display")]
    [InlineData("//display")]
    [InlineData("http://" + Host + "/display")]
    public async Task ExactWireTargetAllowlistRejectsUnlistedAndNormalizedPaths(string path)
    {
        var fixture = new Fixture();
        Assert.Equal(404, (await fixture.Request(path)).Response.StatusCode);
    }

    [Fact]
    public async Task MethodHostSocketPeerAndForwardingAreCheckedBeforeServing()
    {
        var fixture = new Fixture();
        Assert.Equal(405, (await fixture.Request("/display", method: "POST")).Response.StatusCode);
        Assert.Equal(405, (await fixture.Request("/display", method: "HEAD")).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request("/display", host: "localhost:54119")).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request("/display", peer: ListenAddress)).Response.StatusCode);
        Assert.Equal(403, (await fixture.Request("/display", forwarded: true)).Response.StatusCode);
        Assert.Equal(400, (await fixture.Request("/api/operations/overview", body: "unexpected")).Response.StatusCode);
        Assert.Equal("waiting", fixture.Health.Snapshot().OverviewFeed.State);
    }

    [Fact]
    public void ControllerCommandsRequireDirectLoopbackAndAnExplicitSameOriginHeader()
    {
        var request = new DefaultHttpContext();
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        request.Request.Scheme = "http";
        request.Request.Host = new("localhost:54110");

        Assert.False(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
        request.Request.Headers["X-HomeOps-Display-Control"] = "1";
        Assert.True(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
        request.Request.Headers.Origin = "https://foreign.example";
        Assert.False(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
        request.Request.Headers.Origin = "http://localhost:54110";
        Assert.True(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
        request.Request.Headers["Forwarded"] = "for=127.0.0.1";
        Assert.False(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
        request.Request.Headers.Remove("Forwarded");
        request.Connection.RemoteIpAddress = ReceiverAddress;
        Assert.False(PhysicalDisplayEndpoints.IsLocalControlRequest(request));
    }

    [Fact]
    public void ConfigurationWritesRequireBoundedJsonAndSameOriginLoopback()
    {
        var context = new DefaultHttpContext();
        var request = context.Request;
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        request.Scheme = "http";
        request.Host = new("localhost:54110");
        request.Headers["X-HomeOps-Display-Control"] = "1";
        request.ContentLength = 100;
        request.ContentType = "application/json";
        Assert.True(PhysicalDisplayManagementEndpoints.IsConfigurationRequest(context));
        Assert.False(PhysicalDisplayEndpoints.IsLocalControlRequest(context));

        request.ContentType = "text/plain";
        Assert.False(PhysicalDisplayManagementEndpoints.IsConfigurationRequest(context));
        request.ContentType = "application/json";
        request.ContentLength = 4097;
        Assert.False(PhysicalDisplayManagementEndpoints.IsConfigurationRequest(context));
        request.ContentLength = 100;
        request.Headers.Origin = "http://192.168.10.2:54110";
        Assert.False(PhysicalDisplayManagementEndpoints.IsConfigurationRequest(context));
        request.Headers.Origin = "http://localhost:54110";
        request.Headers["X-Forwarded-Host"] = "localhost";
        Assert.False(PhysicalDisplayManagementEndpoints.IsConfigurationRequest(context));
    }

    [Fact]
    public async Task RenderTicketIsOptionalButMustBeAnOpaqueLowercaseId()
    {
        var fixture = new Fixture();
        var ticket = new string('c', 32);
        var tagged = Heartbeat.Replace("\"failedWidgets\":0", $"\"failedWidgets\":0,\"launchId\":\"{ticket}\"");
        Assert.Equal(400, (await fixture.Report(tagged.Replace(ticket, "wrong"))).Response.StatusCode);
        Assert.Equal(204, (await fixture.Report(tagged)).Response.StatusCode);
        Assert.Equal(ticket, fixture.Health.Snapshot().Render.Report?.LaunchId);
    }

    [Fact]
    public async Task OnlyValidNewSameOriginReportsUpdateRenderHealth()
    {
        var fixture = new Fixture();
        Assert.Equal(405, (await fixture.Request("/render-heartbeat")).Response.StatusCode);
        Assert.Equal(403, (await fixture.Report(Heartbeat, "http://different.local")).Response.StatusCode);
        Assert.Equal(415, (await fixture.Report(Heartbeat, contentType: "text/plain")).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(new string(' ', 513))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(Heartbeat.Replace("\"failedWidgets\":0", "\"extra\":0"))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(Heartbeat.Replace(",\"failedWidgets\":0", ""))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(Heartbeat.Replace("\"sequence\":1", "\"sequence\":\"1\""))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(Heartbeat.Replace("\"panels\":10", "\"panels\":0"))).Response.StatusCode);
        Assert.Equal(400, (await fixture.Report(Heartbeat.Replace("\"sequence\":1", "\"sequence\":1,\"sequence\":2"))).Response.StatusCode);
        Assert.Equal("waiting", fixture.Health.Snapshot().Render.State);

        Assert.Equal(204, (await fixture.Report(Heartbeat)).Response.StatusCode);
        var initial = fixture.Health.Snapshot().Render.LastRenderAt;
        Assert.Equal("fresh", fixture.Health.Snapshot().Render.State);
        fixture.Clock.Advance(1);
        Assert.Equal(409, (await fixture.Report(Heartbeat)).Response.StatusCode);
        Assert.Equal(initial, fixture.Health.Snapshot().Render.LastRenderAt);

        var newer = Heartbeat.Replace(new string('a', 32), new string('b', 32))
            .Replace("\"documentHeight\":1080", "\"documentHeight\":1200");
        Assert.Equal(204, (await fixture.Report(newer)).Response.StatusCode);
        Assert.Equal("degraded", fixture.Health.Snapshot().Render.State);
        Assert.Equal(409, (await fixture.Report(Heartbeat.Replace("\"sequence\":1", "\"sequence\":2"))).Response.StatusCode);
    }

    [Fact]
    public async Task RenderAndEachFeedAgeIndependentlyAndKeepLastKnownEvidence()
    {
        var fixture = new Fixture();
        await fixture.Report(Heartbeat);
        await fixture.Request("/api/operations/overview");
        fixture.Health.ObserveFeed(DisplayFeedKind.Claude, new([], fixture.Clock.GetUtcNow().AddDays(-1), "stale"));
        fixture.Clock.Advance(21);
        await fixture.Request("/api/operations/overview");
        var status = fixture.Health.Snapshot();
        Assert.Equal("stale", status.Render.State);
        Assert.Equal("fresh", status.OverviewFeed.State);
        Assert.Equal("fresh", status.ClaudeFeed.State);
        Assert.Equal("stale", status.ClaudeFeed.SourceStatus);

        fixture.Clock.Advance(15);
        status = fixture.Health.Snapshot();
        Assert.Equal("fresh", status.OverviewFeed.State);
        Assert.Equal("stale", status.ClaudeFeed.State);
        Assert.NotNull(status.ClaudeFeed.LastSuccessAt);
        Assert.NotNull(status.Render.Report);
    }

    private static string Body(HttpContext context) => Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    private sealed class Fixture
    {
        private readonly PhysicalDisplayRequests _requests;

        internal Fixture(string profileId = "overview-c2", string? layout = null)
        {
            Health = new(Clock);
            Thumbnails = new(Clock);
            VacuumMaps = new();
            var profile = PhysicalDisplayProfile.Find(profileId)!;
            using var provider = new PhysicalFileProvider(WebRoot());
            var collector = new OperationsCollector([], Clock, NullLogger<OperationsCollector>.Instance);
            _requests = new(new(ListenAddress, 54119, ReceiverAddress), profile, profile.LoadAssets(provider),
                collector, Health, NullLogger.Instance, contextualLayout: layout, thumbnailCache: Thumbnails,
                vacuumMaps: VacuumMaps);
        }

        internal Clock Clock { get; } = new();
        internal DisplayDeliveryHealth Health { get; }
        internal U1ThumbnailCache Thumbnails { get; }
        internal RoborockMapCache VacuumMaps { get; }

        internal Task<HttpContext> Report(string body, string origin = Origin, string contentType = "application/json") =>
            Request("/render-heartbeat", method: "POST", body: body, origin: origin, contentType: contentType);

        internal async Task<HttpContext> Request(string rawTarget, string host = Host, string method = "GET",
            IPAddress? peer = null, bool forwarded = false, string? body = null, string? origin = null,
            string? contentType = null)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = peer ?? ReceiverAddress;
            context.Request.Host = new(host);
            context.Request.Method = method;
            context.Request.Path = "/display";
            context.Features.Get<IHttpRequestFeature>()!.RawTarget = rawTarget;
            context.Response.Body = new MemoryStream();
            if (forwarded) context.Request.Headers["X-Forwarded-For"] = ReceiverAddress.ToString();
            if (origin is not null) context.Request.Headers.Origin = origin;
            if (body is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
                context.Request.ContentType = contentType;
            }

            await _requests.HandleAsync(context);
            return context;
        }

        private static string WebRoot()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var root = Path.Combine(directory.FullName, "src", "HomeOps.Api", "wwwroot");
                if (Directory.Exists(root)) return root;
            }

            throw new DirectoryNotFoundException("HomeOps web assets were not found from the test output directory.");
        }
    }

    private sealed class EmptyWebEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "HomeOps tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
