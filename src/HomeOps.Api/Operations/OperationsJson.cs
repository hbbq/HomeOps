using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static class OperationsJson
{
    public static JsonElement Required(JsonElement parent, string name, JsonValueKind kind)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value) || value.ValueKind != kind)
        {
            throw new InvalidDataException($"Missing or invalid source field: {name}.");
        }

        return value;
    }

    public static string RequiredText(JsonElement parent, string name, int maxLength)
    {
        var value = Required(parent, name, JsonValueKind.String).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl))
        {
            throw new InvalidDataException($"Invalid source text field: {name}.");
        }

        return value;
    }

    public static DateTimeOffset ObservationTime(JsonElement parent, string name, DateTimeOffset now)
    {
        var value = Required(parent, name, JsonValueKind.String);
        var text = value.GetString()!;
        var hasOffset = text.Contains('T') && (text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-'));
        if (!hasOffset || !value.TryGetDateTimeOffset(out var timestamp) || timestamp > now.AddMinutes(1))
        {
            throw new InvalidDataException($"Invalid source observation time: {name}.");
        }

        return timestamp.ToUniversalTime();
    }
}
