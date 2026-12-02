using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomeOps.Api.Data;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.Displays.Physical;

internal static class PhysicalDisplayManagementEndpoints
{
    private const string Admin = "/admin/displays";
    private const string Api = "/api/operations/physical-displays";
    private const int MaxSettingsBytes = 4096;
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static void MapPhysicalDisplayManagement(this WebApplication app)
    {
        app.MapGet(Admin, (HttpContext context) => Page(context, "index.html", "text/html; charset=utf-8"))
            .ExcludeFromDescription();
        app.MapGet(Admin + "/index.html", (HttpContext context) => Page(context, "index.html", "text/html; charset=utf-8"))
            .ExcludeFromDescription();
        app.MapGet(Admin + "/styles.css", (HttpContext context) => Page(context, "styles.css", "text/css; charset=utf-8"))
            .ExcludeFromDescription();
        app.MapGet(Admin + "/app.js", (HttpContext context) => Page(context, "app.js", "text/javascript; charset=utf-8"))
            .ExcludeFromDescription();

        app.MapGet(Api, CatalogAsync).ExcludeFromDescription();
        app.MapPut(Api + "/{id}/configuration", SaveAsync).ExcludeFromDescription();
    }

    private static IResult Page(HttpContext context, string asset, string contentType)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!OperationsCenterExtensions.IsDirectLocalRequest(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; " +
            "connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var stream = typeof(PhysicalDisplayManagementEndpoints).Assembly.GetManifestResourceStream("PhysicalDisplayAdmin." + asset);
        return stream is null ? Results.NotFound() : Results.File(stream, contentType);
    }

    private static async Task<IResult> CatalogAsync(HttpContext context, DisplayManagementConfiguration configuration,
        IDbContextFactory<HomeOpsDbContext> database, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!OperationsCenterExtensions.IsDirectLocalRequest(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var catalog = configuration.Catalog();
        var sensors = await ReadMotionSensorsAsync(database, token);
        return Results.Ok(new { catalog.ActiveId, catalog.Displays, catalog.Profiles, catalog.ConfigurationState,
            sensors = sensors ?? [], sensorCatalogState = sensors is null ? "unavailable" : "ready" });
    }

    private static async Task<IResult> SaveAsync(HttpContext context, string id, DisplayManagementConfiguration configuration,
        DisplayOperationalHistory history, IDbContextFactory<HomeOpsDbContext> database, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsConfigurationRequest(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxSettingsBytes;

        DisplayManagedSettings? settings;
        try
        {
            settings = await JsonSerializer.DeserializeAsync<DisplayManagedSettings>(context.Request.Body, SettingsJson, token);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { outcome = "invalid-settings", message = "Provide a valid display configuration." });
        }

        if (settings is null)
            return Results.BadRequest(new { outcome = "invalid-settings", message = "A display configuration is required." });

        var catalog = configuration.Catalog();
        var existing = catalog.Displays.SingleOrDefault(display => display.Id == id);
        if (existing is null)
            return Results.NotFound(new { outcome = "unknown-display", message = "This display is not configured." });

        if (settings.SensorDeviceId is { Length: > 0 } deviceId && settings.SensorPointKey is { Length: > 0 } pointKey &&
            (!string.Equals(deviceId, existing.Settings.SensorDeviceId, StringComparison.OrdinalIgnoreCase) ||
                pointKey != existing.Settings.SensorPointKey))
        {
            var sensors = await ReadMotionSensorsAsync(database, token);
            if (sensors is null)
                return Results.Json(new { outcome = "sensor-inventory-unavailable", message = "Motion sensor inventory is unavailable." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (!sensors.Any(sensor => sensor.DeviceId.Equals(deviceId, StringComparison.OrdinalIgnoreCase) && sensor.PointKey == pointKey))
                return Results.BadRequest(new { outcome = "invalid-settings", message = "Select an enabled SmartThings motion point." });
        }

        var result = configuration.Save(id, settings);
        if (result.Outcome == "saved" && existing.Active)
            history.RecordAction("configuration", "save", result.Outcome);

        return result.Outcome switch
        {
            "saved" or "unchanged" => Results.Ok(result),
            "unknown-display" => Results.NotFound(result),
            "store-unavailable" => Results.Json(result, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.BadRequest(result)
        };
    }

    internal static bool IsConfigurationRequest(HttpContext context) =>
        PhysicalDisplayEndpoints.IsLocalControlRequest(context, hasJsonPayload: true) && context.Request.HasJsonContentType();

    private static async Task<DisplaySensorChoice[]?> ReadMotionSensorsAsync(IDbContextFactory<HomeOpsDbContext> database,
        CancellationToken token)
    {
        try
        {
            await using var db = await database.CreateDbContextAsync(token);
            return await db.MeasurementPoints.AsNoTracking()
                .Where(point => point.Device.IsEnabled && point.Device.Source == "smartthings" && point.Kind == "boolean" &&
                    point.Key.EndsWith("/motionSensor/motion"))
                .OrderBy(point => point.Device.Name).ThenBy(point => point.Key).Take(250)
                .Select(point => new DisplaySensorChoice(point.Device.SourceDeviceId, point.Key, point.Device.Name))
                .ToArrayAsync(token);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is DbException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record DisplaySensorChoice(string DeviceId, string PointKey, string Name);
}
