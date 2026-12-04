using System.Net;
using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexMonitorEndpointTests
{
    [Theory]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", null, true)]
    [InlineData(true, "::ffff:127.0.0.1", "::1", 54109, "[::1]:54109", null, true)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "Forwarded", false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "X-Forwarded-For", false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "Via", false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "CF-Connecting-IP", false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "Origin", false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", "Sec-Fetch-Site", false)]
    [InlineData(true, "127.0.0.1", "192.168.1.25", 54109, "localhost:54109", null, false)]
    [InlineData(true, "192.168.1.88", "127.0.0.1", 54109, "localhost:54109", null, false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54110, "localhost:54109", null, false)]
    [InlineData(true, "127.0.0.1", "127.0.0.1", 54109, "remote.example:54109", null, false)]
    [InlineData(false, "127.0.0.1", "127.0.0.1", 54109, "localhost:54109", null, false)]
    public void DetailsRequireDirectLocalHttps(bool tls, string peer, string local, int port, string host, string? header, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = tls ? "https" : "http";
        context.Request.Host = HostString.FromUriComponent(host);
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        context.Connection.LocalPort = port;
        if (header is not null) context.Request.Headers[header] = "https://external.example";
        Assert.Equal(expected, CodexMonitorEndpoints.RequestAllowed(context, 54109));
    }

    [Fact]
    public void UserCanOpenTheStaticShellFromALinkButCannotFetchItsApiAcrossOrigins()
    {
        var request = new DefaultHttpContext();
        request.Request.Scheme = "https";
        request.Request.Host = new("localhost", 54109);
        request.Connection.LocalPort = 54109;
        request.Connection.LocalIpAddress = IPAddress.Loopback;
        request.Connection.RemoteIpAddress = IPAddress.Loopback;
        request.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        request.Request.Headers["Sec-Fetch-Mode"] = "navigate";
        request.Request.Headers["Sec-Fetch-Dest"] = "document";
        request.Request.Headers["Sec-Fetch-User"] = "?1";
        request.Request.Path = CodexMonitorEndpoints.Page;
        Assert.True(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexMonitorEndpoints.CompactPage + "/";
        Assert.True(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexMonitorEndpoints.CompactPage + "/app.js";
        Assert.False(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexMonitorEndpoints.Api + "/compact";
        Assert.False(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexMonitorEndpoints.Api + "/live";
        Assert.False(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexAnalyticsEndpoints.Page + "/";
        Assert.True(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexAnalyticsEndpoints.Page + "/app.js";
        Assert.False(CodexMonitorEndpoints.RequestAllowed(request, 54109));
        request.Request.Path = CodexAnalyticsEndpoints.Api + "/usage";
        Assert.False(CodexMonitorEndpoints.RequestAllowed(request, 54109));
    }

    [Fact]
    public void OverviewNeverSerializesTaskText()
    {
        const string privateText = "private sentinel";
        var evidence = new CodexEvidence("jsonl", null, null, "fresh");
        CodexValue<string> status = new("unknown", evidence);
        var id = "abcdefabcdefabcdefabcdef";
        var row = new CodexLiveThread(id, null, "root", null, null, null, null, null, null, status,
            status, status, null, null, null, null, evidence, [new("spawn", privateText, DateTimeOffset.UtcNow, evidence)]);
        var snapshot = new CodexLiveSnapshot(1, "1", DateTimeOffset.UtcNow, 24, true,
            new("partial", "scope", true, true, false), [], new(0, 0, 0, "partial"), [id], [row]);
        var overview = Assert.IsAssignableFrom<IValueHttpResult>(CodexMonitorEndpoints.ReadOverview(snapshot));
        var detail = Assert.IsAssignableFrom<IValueHttpResult>(CodexMonitorEndpoints.ReadThread(snapshot, id, true, DateTimeOffset.UtcNow));
        Assert.DoesNotContain(privateText, JsonSerializer.Serialize(overview.Value));
        Assert.Contains(privateText, JsonSerializer.Serialize(detail.Value));
        var disabled = Assert.IsAssignableFrom<IValueHttpResult>(CodexMonitorEndpoints.ReadThread(snapshot, id, false, DateTimeOffset.UtcNow));
        Assert.DoesNotContain(privateText, JsonSerializer.Serialize(disabled.Value));
    }
}
