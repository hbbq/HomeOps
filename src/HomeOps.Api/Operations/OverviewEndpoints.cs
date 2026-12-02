using System.Net;

namespace HomeOps.Api.Operations;

internal static class OverviewEndpoints
{
    internal static void RestrictOverviewToLoopback(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            var address = context.Connection.RemoteIpAddress;
            if ((path.StartsWithSegments("/operations/overview") ||
                 path.StartsWithSegments("/operations/overview-a") ||
                 path.StartsWithSegments("/operations/overview-c") ||
                 path.StartsWithSegments("/operations/overview-c2") ||
                 path.StartsWithSegments("/operations/overview-d") ||
                 path.StartsWithSegments("/operations/physical-display") ||
                 path.StartsWithSegments("/api/operations/overview")) &&
                (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });

    internal static void MapOperationsOverview(this WebApplication app)
    {
        app.MapGet("/operations/overview", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-a", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-c", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-c2", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview-d", Page).ExcludeFromDescription();
        app.MapGet("/operations/overview/information-manifest.v1.json", () =>
            Results.Bytes(OverviewSelection.Default.ManifestJson, "application/json; charset=utf-8"))
            .ExcludeFromDescription();
        app.MapGet("/api/operations/overview", (HttpContext context, OperationsCollector collector) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(collector.OverviewSnapshot());
        }).ExcludeFromDescription();
    }

    private static IResult Page(IWebHostEnvironment environment)
    {
        var page = environment.WebRootFileProvider.GetFileInfo("operations/overview/display.html");
        return page.Exists ? Results.File(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
    }
}
