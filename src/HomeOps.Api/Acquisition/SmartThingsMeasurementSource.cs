using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using HomeOps.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeOps.Api.Acquisition;

public sealed class SmartThingsMeasurementSource(
    IHttpClientFactory httpClientFactory,
    IOptions<SmartThingsOptions> options,
    ILogger<SmartThingsMeasurementSource> logger,
    IDbContextFactory<HomeOpsDbContext> dbContextFactory,
    SmartThingsMotionMonitor? motionMonitor = null) : ITrackedMeasurementSource
{
    private const string SourceName = "smartthings";

    private static readonly IReadOnlyDictionary<(string Capability, string Attribute), MeasurementDefinition>
        SupportedMeasurements = new Dictionary<(string, string), MeasurementDefinition>
        {
            [("temperatureMeasurement", "temperature")] = new("Temperature", "temperature"),
            [("relativeHumidityMeasurement", "humidity")] = new("Relative humidity", "humidity"),
            [("battery", "battery")] = new("Battery", "battery"),
            [("powerMeter", "power")] = new("Power", "power"),
            [("energyMeter", "energy")] = new("Energy", "energy"),
            [("motionSensor", "motion")] = new("Motion", "boolean", "active", "inactive"),
            [("contactSensor", "contact")] = new("Contact", "boolean", "open", "closed")
        };

    private readonly SmartThingsOptions _options = options.Value;

    public async Task<IReadOnlyCollection<MeasurementSample>> ReadAsync(CancellationToken cancellationToken) =>
        (await ReadCycleAsync(cancellationToken, captureInventoryFailure: false)).Samples;

    string ITrackedMeasurementSource.SourceId => SourceName;

    Task<AcquisitionReadResult> ITrackedMeasurementSource.ReadTrackedAsync(CancellationToken cancellationToken) =>
        ReadCycleAsync(cancellationToken, captureInventoryFailure: true);

    private async Task<AcquisitionReadResult> ReadCycleAsync(
        CancellationToken cancellationToken, bool captureInventoryFailure)
    {
        var httpClient = httpClientFactory.CreateClient("SmartThings");
        DateTimeOffset? inventoryContact = null;
        IReadOnlyCollection<SmartThingsDevice> devices;
        try
        {
            devices = await GetDevicesAsync(httpClient, time => inventoryContact = time, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            motionMonitor?.ReportUnavailable(AcquisitionReadResult.Failure(exception));
            if (!captureInventoryFailure)
                throw;
            logger.LogWarning(exception, "Could not refresh SmartThings device inventory");
            return new AcquisitionReadResult([], inventoryContact, FailedCount: 1,
                Fault: AcquisitionReadResult.Failure(exception));
        }

        var motionDevice = motionMonitor is { IsConfigured: true }
            ? devices.FirstOrDefault(device => motionMonitor.Matches(device.Id)) : null;
        if (motionDevice is null)
            motionMonitor?.ReportMissing("sensor-not-in-inventory");

        Task? motionRead = null;
        var maxConcurrency = Math.Clamp(_options.MaxConcurrentDeviceReads, 1, 16);
        using var concurrency = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var reads = await Task.WhenAll(devices.Select(ReadDeviceAsync));
        if (motionRead is not null)
            await motionRead;
        var samples = reads.SelectMany(read => read.Samples).ToArray();
        var listed = devices.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        var readDevices = reads.Where(read => read.Fault is null).Select(read => read.Id).ToHashSet(StringComparer.Ordinal);
        var contact = reads.Select(read => read.ContactAt).Append(inventoryContact).Max();
        var failed = reads.Length - readDevices.Count;
        var missing = samples.Length == 0 && failed == 0 ? 1 : 0;
        return new AcquisitionReadResult(samples, contact, listed, readDevices,
            MissingCount: missing, FailedCount: failed,
            Fault: AcquisitionReadResult.CombineFaults(reads.Select(read => read.Fault), missing));

        async Task<DeviceRead> ReadDeviceAsync(SmartThingsDevice device)
        {
            await concurrency.WaitAsync(cancellationToken);
            DateTimeOffset? contactedAt = null;
            try
            {
                var escapedDeviceId = Uri.EscapeDataString(device.Id);
                using var status = await GetJsonAsync(httpClient, new Uri($"devices/{escapedDeviceId}/status", UriKind.Relative),
                    time => contactedAt = time, cancellationToken);
                if (status.RootElement.ValueKind != JsonValueKind.Object ||
                    !status.RootElement.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException("SmartThings status has no components object.");
                }

                var mapped = MapStatus(device.Id, device.Name, status.RootElement, DateTimeOffset.UtcNow);
                if (ReferenceEquals(device, motionDevice))
                    motionRead = motionMonitor!.ObserveAsync(httpClient, device.Id, device.LocationId, mapped,
                        TimeProvider.System, cancellationToken);

                var contacts = mapped.Where(sample => sample.PointKey.EndsWith("/contactSensor/contact", StringComparison.Ordinal)).ToArray();
                if (contacts.Length == 0 || device.LocationId is null)
                {
                    return new DeviceRead(device.Id, mapped, contactedAt);
                }

                try
                {
                    await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
                    var stored = await db.Devices.AsNoTracking().Include(x => x.MeasurementPoints)
                        .SingleOrDefaultAsync(x => x.Source == SourceName && x.SourceDeviceId == device.Id, cancellationToken);
                    var progress = stored is null || contacts.Any(sample => !stored.MeasurementPoints.Any(point => point.Key == sample.PointKey))
                        ? new ContactHistoryProgress()
                        : new ContactHistoryProgress(stored.ContactHistoryCheckedAt, stored.ContactHistoryNextPage, stored.ContactHistoryScanStartedAt);
                    var history = await SmartThingsContactHistory.ReadAsync(httpClient, device.Id, device.LocationId,
                        contacts.Select(sample => sample.PointKey), progress, DateTimeOffset.UtcNow, cancellationToken);
                    var enriched = mapped.Select(sample => history.TryGetValue(sample.PointKey, out var update)
                        ? sample with { ContactHistory = update } : sample).ToArray();
                    return new DeviceRead(device.Id, enriched, contactedAt);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // Contact-history backfill is independent of current status collection.
                    logger.LogWarning("Could not read contact history for device {DeviceId} ({ErrorType}); retaining history progress",
                        device.Id, exception.GetType().Name);
                    return new DeviceRead(device.Id, mapped, contactedAt);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (ReferenceEquals(device, motionDevice))
                    motionMonitor!.ReportUnavailable(AcquisitionReadResult.Failure(exception));
                logger.LogWarning(exception, "Could not read SmartThings device {DeviceId}; continuing with other devices", device.Id);
                return new DeviceRead(device.Id, [], contactedAt, AcquisitionReadResult.Failure(exception));
            }
            finally
            {
                concurrency.Release();
            }
        }
    }

    private async Task<IReadOnlyCollection<SmartThingsDevice>> GetDevicesAsync(
        HttpClient httpClient, Action<DateTimeOffset> onContact, CancellationToken cancellationToken)
    {
        var devices = new Dictionary<string, SmartThingsDevice>(StringComparer.Ordinal);
        var visitedPages = new HashSet<Uri>();
        Uri? pageUri = new("devices", UriKind.Relative);

        while (pageUri is not null)
        {
            var absolutePageUri = new Uri(httpClient.BaseAddress!, pageUri);
            if (!visitedPages.Add(absolutePageUri))
            {
                throw new InvalidOperationException("SmartThings device pagination returned a repeated page URL.");
            }

            using var page = await GetJsonAsync(httpClient, pageUri, onContact, cancellationToken);
            var root = page.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("SmartThings inventory has no items array.");
            }

            foreach (var item in items.EnumerateArray())
            {
                var deviceId = GetNonEmptyString(item, "deviceId");
                if (deviceId is null)
                {
                    continue;
                }

                var name = GetNonEmptyString(item, "label") ?? GetNonEmptyString(item, "name") ?? deviceId;
                devices.TryAdd(deviceId, new SmartThingsDevice(deviceId, name, GetNonEmptyString(item, "locationId")));
            }

            pageUri = GetNextPageUri(httpClient.BaseAddress, root);
        }

        return devices.Values.ToArray();
    }

    internal static IReadOnlyCollection<MeasurementSample> MapStatus(
        string deviceId,
        string deviceName,
        JsonElement status,
        DateTimeOffset collectionTime)
    {
        var samples = new List<MeasurementSample>();
        if (!status.TryGetProperty("components", out var components) || components.ValueKind != JsonValueKind.Object)
        {
            return samples;
        }

        foreach (var component in components.EnumerateObject())
        {
            if (component.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var capability in component.Value.EnumerateObject())
            {
                if (capability.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var attribute in capability.Value.EnumerateObject())
                {
                    if (!SupportedMeasurements.TryGetValue((capability.Name, attribute.Name), out var definition) ||
                        attribute.Value.ValueKind != JsonValueKind.Object ||
                        !attribute.Value.TryGetProperty("value", out var valueElement) ||
                        !TryGetValue(definition, valueElement, out var value))
                    {
                        continue;
                    }

                    string? unit = null;
                    if (attribute.Value.TryGetProperty("unit", out var unitElement) && unitElement.ValueKind == JsonValueKind.String)
                    {
                        unit = unitElement.GetString();
                    }

                    DateTimeOffset? providerTimestamp = null;
                    if (attribute.Value.TryGetProperty("timestamp", out var timestampElement) &&
                        timestampElement.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(
                            timestampElement.GetString(),
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out var sourceTimestamp))
                    {
                        providerTimestamp = sourceTimestamp;
                    }

                    var pointName = component.Name == "main"
                        ? definition.Name
                        : $"{definition.Name} ({component.Name})";

                    samples.Add(new MeasurementSample(
                        SourceName,
                        deviceId,
                        deviceName,
                        $"{component.Name}/{capability.Name}/{attribute.Name}",
                        pointName,
                        definition.Kind,
                        unit,
                        value,
                        providerTimestamp ?? collectionTime)
                    {
                        ConfirmedAt = collectionTime,
                        ProviderReportedAt = providerTimestamp
                    });
                }
            }
        }

        return samples;
    }

    internal static bool Supports(string capability, string attribute) =>
        SupportedMeasurements.ContainsKey((capability, attribute));

    internal static bool TryNormalizeValue(string capability, string attribute, JsonElement valueElement, out decimal value)
    {
        value = default;
        return SupportedMeasurements.TryGetValue((capability, attribute), out var definition) &&
            TryGetValue(definition, valueElement, out value);
    }

    private static bool TryGetValue(
        MeasurementDefinition definition,
        JsonElement valueElement,
        out decimal value)
    {
        value = default;

        if (definition.TrueValue is null)
        {
            return valueElement.ValueKind == JsonValueKind.Number && valueElement.TryGetDecimal(out value);
        }

        if (valueElement.ValueKind == JsonValueKind.String)
        {
            var stringValue = valueElement.GetString();
            if (string.Equals(stringValue, definition.TrueValue, StringComparison.OrdinalIgnoreCase))
            {
                value = 1;
                return true;
            }

            if (string.Equals(stringValue, definition.FalseValue, StringComparison.OrdinalIgnoreCase))
            {
                value = 0;
                return true;
            }
        }

        return false;
    }

    private static async Task<JsonDocument> GetJsonAsync(
        HttpClient httpClient, Uri requestUri, Action<DateTimeOffset> onContact,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        onContact(DateTimeOffset.UtcNow);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static Uri? GetNextPageUri(Uri? baseAddress, JsonElement root)
    {
        if (baseAddress is null ||
            !root.TryGetProperty("_links", out var links) ||
            links.ValueKind != JsonValueKind.Object ||
            !links.TryGetProperty("next", out var next) ||
            next.ValueKind != JsonValueKind.Object ||
            GetNonEmptyString(next, "href") is not { } href)
        {
            return null;
        }

        var nextUri = new Uri(baseAddress, href);
        if (!string.Equals(nextUri.Scheme, baseAddress.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(nextUri.Host, baseAddress.Host, StringComparison.OrdinalIgnoreCase) ||
            nextUri.Port != baseAddress.Port)
        {
            throw new InvalidOperationException("SmartThings device pagination returned a URL outside the configured API origin.");
        }

        return nextUri;
    }

    private static string? GetNonEmptyString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()
            : null;

    private sealed record MeasurementDefinition(
        string Name,
        string Kind,
        string? TrueValue = null,
        string? FalseValue = null);
    private sealed record SmartThingsDevice(string Id, string Name, string? LocationId);

    private sealed record DeviceRead(string Id, IReadOnlyCollection<MeasurementSample> Samples,
        DateTimeOffset? ContactAt, string? Fault = null);
}
