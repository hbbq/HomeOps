using System.Text.Json;
using System.Text.Json.Serialization;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Http.Features;

namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayRequests(
    PhysicalDisplayNetwork network,
    PhysicalDisplayProfile profile,
    IReadOnlyDictionary<string, PhysicalDisplayAsset> assets,
    OperationsCollector collector,
    DisplayDeliveryHealth health,
    ILogger logger,
    int? officeTemperaturePointId = null,
    string? contextualLayout = null,
    U1ThumbnailCache? thumbnailCache = null,
    RoborockMapCache? vacuumMaps = null)
{
    internal const int MaxHeartbeatBytes = 512;
    private const int MaxFeedBytes = 512 * 1024;
    private const string HeartbeatPath = "/render-heartbeat";
    private const string ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
        "connect-src 'self'; frame-src 'self'; frame-ancestors 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'";
    private static readonly JsonSerializerOptions HeartbeatJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict
    };

    internal async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        response.Headers.XContentTypeOptions = "nosniff";

        if (!network.ReceiverAddress.Equals(context.Connection.RemoteIpAddress) ||
            !string.Equals(request.Host.Value, network.Host, StringComparison.Ordinal) ||
            request.Headers.Keys.Any(key => key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Match the exact wire target. Anything rewritten or normalized by the HTTP parser still
        // has to match this allowlist, including percent encoding, duplicate slashes and queries.
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        var asset = assets.GetValueOrDefault(target);
        var feed = target switch
        {
            _ when target == profile.OverviewFeedPath => DisplayFeedKind.Overview,
            PhysicalDisplayProfile.ClaudeFeedPath => DisplayFeedKind.Claude,
            _ => (DisplayFeedKind?)null
        };

        var contextual = profile == PhysicalDisplayProfile.DeveloperOverview && contextualLayout is "a" or "b" or "c";
        var thumbnailToken = contextual ? DeveloperPrinterContext.ThumbnailToken(target) : null;
        var mapKey = contextual ? RoborockMapCache.ImageKey(target) : null;

        if (target == HeartbeatPath)
        {
            if (request.Method != HttpMethods.Post)
                MethodNotAllowed(response, "POST");
            else
                await HandleHeartbeatAsync(context);
        }
        else if (asset is null && feed is null && thumbnailToken is null && mapKey is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
        }
        else if (request.Method != HttpMethods.Get)
        {
            MethodNotAllowed(response, "GET");
        }
        else if (request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
        }
        else if (asset is not null)
        {
            await WriteAsync(context, asset.Content, asset.ContentType);
        }
        else if (thumbnailToken is not null)
        {
            if (thumbnailCache?.Get(thumbnailToken) is { } thumbnail)
                await WriteAsync(context, thumbnail.Content, thumbnail.ContentType);
            else
                response.StatusCode = StatusCodes.Status404NotFound;
        }
        else if (mapKey is not null)
        {
            if (vacuumMaps?.Get(mapKey) is { } map)
                await WriteAsync(context, map, "image/png");
            else
                response.StatusCode = StatusCodes.Status404NotFound;
        }
        else
        {
            await HandleFeedAsync(context, feed!.Value);
        }
    }

    private async Task HandleHeartbeatAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (!string.Equals(request.Headers.Origin.ToString(), network.Origin, StringComparison.Ordinal))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!request.HasJsonContentType())
        {
            response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        if (request.ContentLength is not (> 0 and <= MaxHeartbeatBytes))
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        RenderHeartbeat? report;
        try
        {
            report = await JsonSerializer.DeserializeAsync<RenderHeartbeat>(request.Body, HeartbeatJson, context.RequestAborted);
        }
        catch (JsonException)
        {
            response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var developerOverview = profile == PhysicalDisplayProfile.DeveloperOverview;
        var allowExtraPanel = developerOverview && contextualLayout is "b" or "c";
        response.StatusCode = report is null || !report.IsValid(profile.Panels, allowExtraPanel, developerOverview) ||
            report.DeveloperTopbar is not null && !developerOverview ? StatusCodes.Status400BadRequest :
            health.ObserveRender(report) ? StatusCodes.Status204NoContent : StatusCodes.Status409Conflict;
    }

    internal bool CanServeFeeds() =>
        CreateFeed(DisplayFeedKind.Overview, reportFailure: false) is not null &&
        CreateFeed(DisplayFeedKind.Claude, reportFailure: false) is not null;

    private async Task HandleFeedAsync(HttpContext context, DisplayFeedKind kind)
    {
        var feed = CreateFeed(kind, reportFailure: true);
        if (feed is null)
        {
            health.ObserveFeed(kind, null);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await WriteAsync(context, feed.Data, "application/json; charset=utf-8");
        health.ObserveFeed(kind, feed);
    }

    private DisplayFeed? CreateFeed(DisplayFeedKind kind, bool reportFailure)
    {
        try
        {
            var feed = kind == DisplayFeedKind.Overview
                ? profile.Overview(collector, officeTemperaturePointId, contextualLayout)
                : profile.Claude(collector);
            return feed is { Data.Length: <= MaxFeedBytes } ? feed : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            if (reportFailure)
                logger.LogWarning("Physical display feed {Feed} projection failed ({FailureType})", kind, error.GetType().Name);
            return null;
        }
    }

    private static Task WriteAsync(HttpContext context, byte[] data, string contentType)
    {
        context.Response.ContentType = contentType;
        context.Response.ContentLength = data.Length;
        return context.Response.Body.WriteAsync(data, context.RequestAborted).AsTask();
    }

    private static void MethodNotAllowed(HttpResponse response, string allowed)
    {
        response.Headers.Allow = allowed;
        response.StatusCode = StatusCodes.Status405MethodNotAllowed;
    }
}
