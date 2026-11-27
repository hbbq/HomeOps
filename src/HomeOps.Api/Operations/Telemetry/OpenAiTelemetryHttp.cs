using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static class TelemetryHttp
{
    private const int MaximumBodyBytes = 4 * 1024 * 1024;

    public static async Task<JsonDocument> GetAsync(HttpClient client, Uri uri, string secret,
        TimeProvider time, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var now = time.GetUtcNow();
            var retry = response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => response.Headers.RetryAfter?.Date
                    ?? now.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5)),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => now.AddMinutes(15),
                _ => now.AddMinutes(1)
            };
            throw new TelemetryRequestException(response.StatusCode, BoundRetry(retry, now));
        }

        if (response.Content.Headers.ContentLength > MaximumBodyBytes)
        {
            throw new InvalidDataException("Telemetry response exceeds its size limit.");
        }

        await using var wire = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var safe = new MemoryStream();
        var buffer = new byte[16_384];
        while (true)
        {
            var read = await wire.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }
            if (safe.Length + read > MaximumBodyBytes)
            {
                throw new InvalidDataException("Telemetry response exceeds its size limit.");
            }
            safe.Write(buffer, 0, read);
        }
        return JsonDocument.Parse(safe.GetBuffer().AsMemory(0, (int)safe.Length));
    }

    internal static string? String(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? NonNegativeInteger(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integer) && integer >= 0
            ? integer : null;

    internal static string? DisplayName(string? value, string secret)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 96 ||
            value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("waka_", StringComparison.OrdinalIgnoreCase) ||
            value.Contains(secret, StringComparison.Ordinal) ||
            value.Any(character => !char.IsLetterOrDigit(character) && character is not (' ' or '-' or '_' or '.' or '+')))
        {
            return null;
        }
        return value;
    }

    internal static JsonElement Array(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var element) ||
            element.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Missing telemetry collection.");
        }
        return element;
    }

    private static DateTimeOffset BoundRetry(DateTimeOffset retry, DateTimeOffset now) =>
        retry < now.AddSeconds(5) ? now.AddSeconds(5) : retry > now.AddDays(1) ? now.AddDays(1) : retry;
}

internal sealed class TelemetryRequestException(HttpStatusCode status, DateTimeOffset retryAt)
    : HttpRequestException("The telemetry provider rejected the request.", null, status)
{
    internal DateTimeOffset RetryAt { get; } = retryAt;
}
