using System.Net;
using HomeOps.Api.Displays.Physical;
using Microsoft.AspNetCore.Http.Features;

namespace HomeOps.Api.Operations;

internal static class OverviewEndpoints
{
    internal static void RestrictOverviewToLoopback(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            if (!OverviewRequestAllowed(context))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });

    internal static bool OverviewRequestAllowed(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments(PhysicalDisplayProfile.DeveloperBoardPath) ||
            path.StartsWithSegments(PhysicalDisplayProfile.DeveloperFeedPath) ||
            path.StartsWithSegments(U1ThumbnailCache.PathPrefix.TrimEnd('/')) ||
            path.StartsWithSegments(RoborockMapCache.PathPrefix.TrimEnd('/')))
        {
            return OperationsCenterExtensions.IsDirectLocalRequest(context);
        }

        if (!(path.StartsWithSegments("/operations/overview") ||
              path.StartsWithSegments("/operations/overview-a") ||
              path.StartsWithSegments("/operations/overview-c") ||
              path.StartsWithSegments("/operations/overview-c2") ||
              path.StartsWithSegments("/operations/overview-d") ||
              path.StartsWithSegments("/operations/physical-display") ||
              path.StartsWithSegments("/api/operations/overview")))
        {
            return true;
        }

        var address = context.Connection.RemoteIpAddress;
        return address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
    }

    internal static void MapOperationsOverview(this WebApplication app)
    {
        app.MapGet("/operations/overview", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-a", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-c", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-c2", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-d", Page).ExcludeFromDescription();
        app.MapGet(PhysicalDisplayProfile.DeveloperBoardPath, (IWebHostEnvironment environment) =>
            ReadPage(environment, PhysicalDisplayProfile.DeveloperPagePath[1..])).ExcludeFromDescription();
        app.MapGet("/operations/overview/information-manifest.v1.json", () =>
            Results.Bytes(OverviewSelection.Default.ManifestJson, "application/json; charset=utf-8"))
            .ExcludeFromDescription();
        app.MapGet("/api/operations/overview", (HttpContext context, OperationsCollector collector) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(collector.OverviewSnapshot());
        }).ExcludeFromDescription();

        var officeTemperaturePointId = PhysicalDisplayProfile.OfficeTemperaturePointId(app.Configuration);
        var contextualLayout = PhysicalDisplayProfile.DeveloperContextualLayout(app.Configuration);
        app.MapGet(PhysicalDisplayProfile.DeveloperFeedPath, (HttpContext context, OperationsCollector collector) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var feed = PhysicalDisplayProfile.DeveloperOverview.Overview(collector, officeTemperaturePointId, contextualLayout);
            return Results.Bytes(feed.Data, "application/json; charset=utf-8");
        }).ExcludeFromDescription();

        app.MapGet(U1ThumbnailCache.PathPrefix + "{key}", (HttpContext context, U1ThumbnailCache cache) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
            return DeveloperPrinterContext.ThumbnailToken(target) is { } token &&
                cache.Get(token) is { } thumbnail
                ? Results.Bytes(thumbnail.Content, thumbnail.ContentType)
                : Results.NotFound();
        }).ExcludeFromDescription();

        app.MapGet(RoborockMapCache.PathPrefix + "{key}", (HttpContext context, RoborockMapCache cache) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
            return RoborockMapCache.ImageKey(target) is { } key && cache.Get(key) is { } map
                ? Results.Bytes(map, "image/png")
                : Results.NotFound();
        }).ExcludeFromDescription();
    }

    private static IResult Page(IWebHostEnvironment environment) => ReadPage(environment, "operations/overview/display.html");

    private static IResult ReadPage(IWebHostEnvironment environment, string filePath)
    {
        var page = environment.WebRootFileProvider.GetFileInfo(filePath);
        return page.Exists ? Results.File(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
    }
}
