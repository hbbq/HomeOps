using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomeOps.Api.Forecast;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class SmhiWarningsOptions : OperationsSourceOptions
{
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

internal sealed record SmhiWarning(string Id, string Level, string LevelLabel, string Title, string Area,
    DateTimeOffset PublishedAt, DateTimeOffset StartsAt, DateTimeOffset? EndsAt);
internal sealed record SmhiWarningsData(IReadOnlyList<SmhiWarning> Warnings, bool GeographicCoverageComplete,
    DateTimeOffset RetrievedAt);

internal sealed class SmhiWarningsOperationsSource(
    IOptions<OperationsOptions> options, IOptions<SmhiForecastOptions> forecast,
    IHttpClientFactory clients, TimeProvider clock) : IOperationsSource
{
    internal const string ClientName = "OperationsSmhiWarnings";
    internal const string WarningsUrl = "https://opendata-download-warnings.smhi.se/ibww/api/version/1/warning.json";

    private readonly SmhiWarningsOptions _options = options.Value.SmhiWarnings;
    private readonly SmhiForecastOptions _forecast = forecast.Value;
    private EntityTagHeaderValue? _etag;
    private SmhiWarningsData? _cached;
    private DateTimeOffset? _retryAt;

    public string Key => "smhiWarnings";
    public OperationsSourceOptions Options => _options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        // A dedicated location overrides the whole pair. A partial pair is a configuration error.
        var useForecastLocation = _options.Latitude is null && _options.Longitude is null;
        var latitude = useForecastLocation ? _forecast.Latitude : _options.Latitude;
        var longitude = useForecastLocation ? _forecast.Longitude : _options.Longitude;
        if (latitude is not (>= -90 and <= 90) || longitude is not (>= -180 and <= 180) ||
            _options.IntervalSeconds is < 60 or > 240)
        {
            return new OperationsReading(null, null, NotConfigured: true);
        }

        if (_retryAt > clock.GetUtcNow())
        {
            throw new InvalidDataException("SMHI deferred its next warning request.");
        }

        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, WarningsUrl);
        if (_etag is not null)
        {
            request.Headers.IfNoneMatch.Add(_etag);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotModified && _cached is not null)
        {
            var confirmedAt = clock.GetUtcNow();
            return Reading(_cached with
            {
                Warnings = _cached.Warnings.Where(warning => warning.EndsAt is null || warning.EndsAt > confirmedAt).ToArray(),
                RetrievedAt = confirmedAt
            });
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retry = response.Headers.RetryAfter;
            _retryAt = retry?.Date ?? clock.GetUtcNow() + (retry?.Delta ?? TimeSpan.FromMinutes(5));
        }

        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var now = clock.GetUtcNow();
        var data = Project(document.RootElement, latitude.Value, longitude.Value, now);
        cancellationToken.ThrowIfCancellationRequested();
        var known = _cached?.Warnings.ToDictionary(warning => warning.Id, warning => warning.PublishedAt) ?? [];
        var events = data.Warnings
            .Where(warning => known.GetValueOrDefault(warning.Id) != warning.PublishedAt &&
                now - warning.PublishedAt <= TimeSpan.FromMinutes(5))
            .Select(warning => new OperationsEvent(
                $"smhi-warning:{warning.Id}:{warning.PublishedAt.UtcTicks}", Key, warning.Area,
                "weatherWarning", warning.PublishedAt, now, warning.Level == "RED" ? "error" : "warning",
                $"{warning.LevelLabel}: {warning.Title}", "event"))
            .ToArray();

        _cached = data;
        _etag = response.Headers.ETag;
        return Reading(data, events);
    }

    private static OperationsReading Reading(SmhiWarningsData data, IReadOnlyList<OperationsEvent>? events = null) =>
        new(data, data.RetrievedAt, Events: events);

    internal static SmhiWarningsData Project(JsonElement document, double latitude, double longitude, DateTimeOffset now)
    {
        if (document.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Invalid SMHI warning feed.");
        }

        List<SmhiWarning> warnings = [];
        var coverageComplete = true;
        foreach (var warning in document.EnumerateArray())
        {
            var warningId = OperationsJson.Required(warning, "id", JsonValueKind.Number).GetInt64();
            foreach (var area in OperationsJson.Required(warning, "warningAreas", JsonValueKind.Array).EnumerateArray())
            {
                var level = OperationsJson.Required(area, "warningLevel", JsonValueKind.Object);
                var levelCode = OperationsJson.RequiredText(level, "code", 32);
                if (levelCode == "MESSAGE")
                {
                    continue;
                }

                if (levelCode is not ("YELLOW" or "ORANGE" or "RED"))
                {
                    coverageComplete = false;
                    continue;
                }

                var endsAt = OptionalTime(area, "approximateEnd");
                if (endsAt <= now)
                {
                    continue;
                }

                var contains = IncludesLocation(Property(area, "area"), longitude, latitude);
                if (contains is null)
                {
                    coverageComplete = false;
                }

                if (contains != true)
                {
                    continue;
                }

                var areaId = OperationsJson.Required(area, "id", JsonValueKind.Number).GetInt64();
                var startsAt = OptionalTime(area, "approximateStart") ??
                    throw new InvalidDataException("Missing SMHI warning start time.");
                var publishedAt = OperationsJson.ObservationTime(area, "published", now);
                var title = Localized(Property(area, "eventDescription")) ?? Localized(Property(warning, "event"));
                var areaName = Localized(Property(area, "areaName")) ?? Localized(Property(warning, "areaName"));
                var label = Localized(level);
                if (title is null || areaName is null || label is null || endsAt < startsAt)
                {
                    throw new InvalidDataException("Missing or invalid SMHI warning fields.");
                }

                warnings.Add(new($"{warningId}:{areaId}", levelCode, label, title, areaName, publishedAt, startsAt, endsAt));
            }
        }

        return new(warnings.GroupBy(warning => warning.Id).Select(group => group.MaxBy(warning => warning.PublishedAt)!)
            .OrderByDescending(warning => warning.Level switch { "RED" => 3, "ORANGE" => 2, _ => 1 })
            .ThenBy(warning => warning.StartsAt).ThenBy(warning => warning.Id, StringComparer.Ordinal).ToArray(),
            coverageComplete, now);
    }

    private static DateTimeOffset? OptionalTime(JsonElement parent, string name)
    {
        var value = Property(parent, name);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time))
        {
            return time.ToUniversalTime();
        }

        throw new InvalidDataException($"Invalid SMHI warning time: {name}.");
    }

    private static string? Localized(JsonElement parent)
    {
        var value = Property(parent, "sv");
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl) ? null : text;
    }

    private static bool? IncludesLocation(JsonElement area, double longitude, double latitude)
    {
        var crs = Property(Property(Property(area, "crs"), "properties"), "name");
        if (crs.ValueKind != JsonValueKind.Undefined &&
            (crs.ValueKind != JsonValueKind.String || crs.GetString() != "EPSG:4326"))
        {
            return null;
        }

        var geometry = Property(area, "geometry");
        var type = Property(geometry, "type");
        var coordinates = Property(geometry, "coordinates");
        if (type.ValueKind != JsonValueKind.String || coordinates.ValueKind != JsonValueKind.Array ||
            coordinates.GetArrayLength() == 0)
        {
            return null;
        }

        return type.GetString() switch
        {
            "Polygon" => InsidePolygon(coordinates, longitude, latitude),
            "MultiPolygon" => InsideMultiPolygon(coordinates, longitude, latitude),
            _ => null
        };
    }

    private static bool? InsideMultiPolygon(JsonElement coordinates, double longitude, double latitude)
    {
        var results = coordinates.EnumerateArray().Select(polygon => InsidePolygon(polygon, longitude, latitude)).ToArray();
        return results.Any(result => result is null) ? null : results.Any(result => result == true);
    }

    private static bool? InsidePolygon(JsonElement coordinates, double longitude, double latitude)
    {
        if (coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() == 0)
        {
            return null;
        }

        var rings = coordinates.EnumerateArray().Select(ring => ClassifyRing(ring, longitude, latitude)).ToArray();
        if (rings.Any(ring => ring == RingPosition.Invalid))
        {
            return null;
        }

        // An exact exterior or interior boundary is part of the affected polygon.
        return rings[0] != RingPosition.Outside && rings.Skip(1).All(ring => ring != RingPosition.Inside);
    }

    private static RingPosition ClassifyRing(JsonElement ring, double longitude, double latitude)
    {
        if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() < 4)
        {
            return RingPosition.Invalid;
        }

        var first = Point(ring[0]);
        if (first is null || first != Point(ring[ring.GetArrayLength() - 1]))
        {
            return RingPosition.Invalid;
        }

        var previous = first.Value;
        var inside = false;
        var boundary = false;
        foreach (var coordinate in ring.EnumerateArray().Skip(1))
        {
            if (Point(coordinate) is not { } point)
            {
                return RingPosition.Invalid;
            }

            var cross = (point.X - previous.X) * (latitude - previous.Y) -
                (point.Y - previous.Y) * (longitude - previous.X);
            boundary |= Math.Abs(cross) <= 1e-10 &&
                longitude >= Math.Min(point.X, previous.X) && longitude <= Math.Max(point.X, previous.X) &&
                latitude >= Math.Min(point.Y, previous.Y) && latitude <= Math.Max(point.Y, previous.Y);

            if ((point.Y > latitude) != (previous.Y > latitude) &&
                longitude < (previous.X - point.X) * (latitude - point.Y) / (previous.Y - point.Y) + point.X)
            {
                inside = !inside;
            }

            previous = point;
        }

        return boundary ? RingPosition.Boundary : inside ? RingPosition.Inside : RingPosition.Outside;
    }

    private static (double X, double Y)? Point(JsonElement point)
    {
        if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() < 2 ||
            point[0].ValueKind != JsonValueKind.Number || point[1].ValueKind != JsonValueKind.Number ||
            !point[0].TryGetDouble(out var x) || !point[1].TryGetDouble(out var y) ||
            x is not (>= -180 and <= 180) || y is not (>= -90 and <= 90))
        {
            return null;
        }

        return (x, y);
    }

    private static JsonElement Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private enum RingPosition { Invalid, Outside, Inside, Boundary }
}
