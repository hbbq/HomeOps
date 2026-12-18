using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HomeOps.Api.Acquisition;

internal static partial class SmartThingsLocalParser
{
    [GeneratedRegex(@"^(?:hub emitting event (?<id>[a-fA-F0-9-]{36})|<ZigbeeDevice: (?<id>[a-fA-F0-9-]{36}) [^>]*> emitting event):\s*(?<json>\{.*\})\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex EmittedEvent();

    internal static SmartThingsStreamEvent? Parse(string eventType, string data, DateTimeOffset receivedAt)
    {
        if (eventType != "message" || string.IsNullOrWhiteSpace(data))
            return null;

        SmartThingsStreamEvent parseError = new("parse-error", receivedAt);
        try
        {
            using var envelope = JsonDocument.Parse(data);
            var log = envelope.RootElement;
            if (GetString(log, "message") is not { } message)
                return parseError;

            var match = EmittedEvent().Match(message);
            if (!match.Success)
                return message.StartsWith("hub emitting event ", StringComparison.Ordinal) ||
                    (message.StartsWith("<ZigbeeDevice: ", StringComparison.Ordinal) &&
                        message.Contains("> emitting event:", StringComparison.Ordinal))
                    ? parseError
                    : null;

            if (!Guid.TryParseExact(match.Groups["id"].Value, "D", out var deviceId) || deviceId == Guid.Empty)
                return parseError;

            using var payload = JsonDocument.Parse(match.Groups["json"].Value);
            var eventData = payload.RootElement;
            if (GetString(eventData, "component_id") is not { } component || component.Contains('/') ||
                GetString(eventData, "capability_id") is not { } capability || capability.Contains('/') ||
                GetString(eventData, "attribute_id") is not { } attribute || attribute.Contains('/') ||
                !eventData.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object ||
                !state.TryGetProperty("value", out var valueElement))
            {
                return parseError;
            }

            if (!SmartThingsMeasurementSource.TryNormalizeValue(capability, attribute, valueElement, out var value))
                return SmartThingsMeasurementSource.Supports(capability, attribute)
                    ? parseError
                    : new("unsupported", receivedAt, PointKey: $"{capability}/{attribute}");

            DateTimeOffset? reportedAt = DateTimeOffset.TryParse(GetString(log, "timestamp"),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp) ? timestamp : null;

            return new("measurement", receivedAt, DeviceId: deviceId, PointKey: $"{component}/{capability}/{attribute}",
                Value: value, Unit: GetString(state, "unit"), ReportedAt: reportedAt);
        }
        catch (JsonException)
        {
            return parseError;
        }
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()
            : null;
}
