using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HomeOps.Api.Endpoints;

internal static class MobileTelemetryEndpoints
{
    private const int MaximumBodyBytes = 8192;

    internal static void MapMobileTelemetry(this WebApplication app)
    {
        var routes = app.MapGroup("/api/mobile/telemetry").ExcludeFromDescription();
        routes.MapPost("", UploadAsync);
        routes.MapGet("", ReadAsync);
    }

    internal static bool IsAllowed(HttpContext context) =>
        OperationsCenterExtensions.IsDirectLocalRequest(context) &&
        !context.Request.Headers.ContainsKey("Origin");

    internal static bool TryValidate(MobileTelemetryReport? report, DateTimeOffset now, out DateTimeOffset observedAt)
    {
        observedAt = default;
        return report is
            {
                DeviceId.Length: 64, ObservedAt: { } timestamp,
                BatteryPercent: null or >= 0 and <= 100,
                BatteryTemperatureC: null or >= -100 and <= 150,
                AvailableStorageBytes: null or >= 0,
                ChargingType: null or "ac" or "usb" or "wireless" or "dock" or "other" or "none",
                NetworkType: null or "wifi" or "cellular" or "ethernet" or "vpn" or "bluetooth" or "other" or "none"
            } &&
            report.DeviceId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            (timestamp.EndsWith('Z') || timestamp.EndsWith("+00:00", StringComparison.Ordinal)) &&
            DateTimeOffset.TryParseExact(timestamp, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out observedAt) && observedAt > DateTimeOffset.UnixEpoch &&
            observedAt <= now.AddMinutes(5) &&
            ValidText(report.Model, 100) && ValidText(report.AndroidVersion, 40) &&
            ValidText(report.AppVersion, 40) &&
            (report.WifiName is null || ValidText(report.WifiName, 64));
    }

    private static bool ValidText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);

    private static async Task<IResult> UploadAsync(HttpContext context, MobileTelemetryStore store,
        TimeProvider time, ILogger<MobileTelemetryStore> logger, CancellationToken cancellationToken)
    {
        if (!IsAllowed(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (context.Request.ContentLength > MaximumBodyBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaximumBodyBytes;

        MobileTelemetryReport? report;
        try
        {
            report = await context.Request.ReadFromJsonAsync<MobileTelemetryReport>(
                MobileTelemetryStore.Json, cancellationToken);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new ApiErrorResponse("Invalid mobile telemetry JSON."));
        }

        var receivedAt = time.GetUtcNow();
        if (!TryValidate(report, receivedAt, out var observedAt))
            return Results.BadRequest(new ApiErrorResponse("Invalid mobile telemetry fields."));

        try
        {
            await store.RecordAsync(report!, observedAt, receivedAt, cancellationToken);
            return Results.NoContent();
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            logger.LogWarning("Mobile telemetry storage failed ({FailureType}).", exception.GetType().Name);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ReadAsync(HttpContext context, MobileTelemetryStore store,
        ILogger<MobileTelemetryStore> logger, CancellationToken cancellationToken)
    {
        if (!IsAllowed(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return Results.Ok(await store.ReadAsync(cancellationToken));
        }
        catch (Exception exception) when (IsDatabaseFailure(exception))
        {
            logger.LogWarning("Mobile telemetry storage failed ({FailureType}).", exception.GetType().Name);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool IsDatabaseFailure(Exception exception) =>
        exception is DbException or DbUpdateException or RetryLimitExceededException or TimeoutException;
}

internal sealed record MobileTelemetryReport(
    string? DeviceId, string? ObservedAt, string? Model, int? BatteryPercent, bool? Charging,
    string? ChargingType, double? BatteryTemperatureC, string? NetworkType, string? WifiName,
    long? AvailableStorageBytes, bool? BatterySaver, string? AndroidVersion, string? AppVersion);
