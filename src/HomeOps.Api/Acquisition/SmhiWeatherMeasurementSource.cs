using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

public sealed class SmhiWeatherMeasurementSource(
    IHttpClientFactory httpClientFactory,
    IOptions<SmhiWeatherOptions> options,
    ILogger<SmhiWeatherMeasurementSource> logger) : ITrackedMeasurementSource
{
    private const string SourceName = "smhi";

    private static readonly MeasurementDefinition[] Measurements =
    [
        new("1", "temperature", "Outdoor temperature", "temperature", "\u00B0C"),
        new("6", "relative-humidity", "Relative humidity", "humidity", "%"),
        new("9", "air-pressure-sea-level", "Air pressure at sea level", "pressure", "hPa"),
        new("4", "wind-speed", "Wind speed", "wind-speed", "m/s"),
        new("7", "precipitation", "Hourly precipitation", "precipitation", "mm", IsOptional: true)
    ];

    private readonly SmhiWeatherOptions _options = options.Value;

    public TimeSpan? PollingInterval => TimeSpan.FromMinutes(_options.PollingIntervalMinutes);

    public async Task<IReadOnlyCollection<MeasurementSample>> ReadAsync(CancellationToken cancellationToken) =>
        (await ReadCycleAsync(cancellationToken)).Samples;

    string ITrackedMeasurementSource.SourceId => SourceName;

    Task<AcquisitionReadResult> ITrackedMeasurementSource.ReadTrackedAsync(CancellationToken cancellationToken) =>
        ReadCycleAsync(cancellationToken);

    private async Task<AcquisitionReadResult> ReadCycleAsync(CancellationToken cancellationToken)
    {
        var httpClient = httpClientFactory.CreateClient("SmhiWeather");
        var reads = await Task.WhenAll(Measurements.Select(definition =>
            ReadMeasurementAsync(httpClient, definition, cancellationToken)));
        var samples = reads.Select(read => read.Sample).OfType<MeasurementSample>().ToArray();
        var readPoints = reads.Where(read => read.Fault is null).Select(read => read.Definition.PointKey)
            .ToHashSet(StringComparer.Ordinal);
        var failed = reads.Length - readPoints.Count;
        var missing = reads.Count(read => read.Fault is null && read.Sample is null && !read.Definition.IsOptional);
        var contactAt = reads.Where(read => !read.Definition.IsOptional || read.Sample is not null)
            .Max(read => read.ContactAt);
        return new AcquisitionReadResult(samples, contactAt,
            ReadPoints: readPoints, MissingCount: missing, FailedCount: failed,
            Fault: AcquisitionReadResult.CombineFaults(reads.Select(read => read.Fault), missing));
    }

    private async Task<ParameterRead> ReadMeasurementAsync(
        HttpClient httpClient,
        MeasurementDefinition definition,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? contactedAt = null;
        try
        {
            var stationId = Uri.EscapeDataString(_options.StationId.Trim());
            var requestUri = $"parameter/{definition.ParameterId}/station/{stationId}/period/latest-hour/data.json";
            using var response = await httpClient.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ParameterRead(definition, null, DateTimeOffset.UtcNow);
            }

            response.EnsureSuccessStatusCode();
            contactedAt = DateTimeOffset.UtcNow;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("SMHI response has no observations array.");
            }

            var sample = MapLatestObservation(definition, document.RootElement);
            return new ParameterRead(definition,
                sample is null ? null : sample with { ConfirmedAt = contactedAt, ProviderReportedAt = sample.Timestamp }, contactedAt);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not read SMHI parameter {ParameterId} for station {StationId}. Other weather measurements will continue.",
                definition.ParameterId,
                _options.StationId);
            return new ParameterRead(definition, null, contactedAt, AcquisitionReadResult.Failure(exception));
        }
    }

    private MeasurementSample? MapLatestObservation(MeasurementDefinition definition, JsonElement response)
    {
        if (!response.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        (decimal Value, DateTimeOffset Timestamp)? latest = null;
        foreach (var observation in values.EnumerateArray())
        {
            if (!observation.TryGetProperty("date", out var date) || !date.TryGetInt64(out var milliseconds) ||
                !observation.TryGetProperty("value", out var valueElement) ||
                valueElement.ValueKind != JsonValueKind.String ||
                !decimal.TryParse(valueElement.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
            if (latest is null || timestamp > latest.Value.Timestamp)
            {
                latest = (value, timestamp);
            }
        }

        if (latest is null)
        {
            return null;
        }

        var stationId = _options.StationId.Trim();
        var stationName = string.IsNullOrWhiteSpace(_options.StationName)
            ? $"SMHI station {stationId}"
            : _options.StationName.Trim();
        return new MeasurementSample(
            SourceName,
            stationId,
            stationName,
            definition.PointKey,
            definition.PointName,
            definition.Kind,
            definition.Unit,
            latest.Value.Value,
            latest.Value.Timestamp,
            StoreForEachTimestamp: true);
    }

    private sealed record ParameterRead(MeasurementDefinition Definition, MeasurementSample? Sample, DateTimeOffset? ContactAt,
        string? Fault = null);

    private sealed record MeasurementDefinition(
        string ParameterId,
        string PointKey,
        string PointName,
        string Kind,
        string Unit,
        bool IsOptional = false);
}
