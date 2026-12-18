using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Bounded, read-only experiment. No token refresh, raw log files or database access.
try
{
    if (args.Length != 3 || !IPAddress.TryParse(args[0], out var ip) ||
        ip.GetAddressBytes() is not ([10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]) ||
        !Regex.IsMatch(args[1], "^[a-fA-F0-9]{64}$") ||
        !int.TryParse(args[2], out var seconds) || seconds is < 1 or > 1800 || !Console.IsInputRedirected)
    {
        Console.Error.WriteLine("Expected private IPv4, SHA256 certificate pin, seconds (1-1800) and redirected input.");
        return 2;
    }

    // First line: bearer token or blank. Remaining lines: optional UUID and HomeOps device number.
    var token = Console.ReadLine();
    var ids = new Dictionary<Guid, int>();
    while (Console.ReadLine() is { } line)
        if (line.Split(' ') is [var uuid, var number])
            ids.Add(Guid.Parse(uuid), int.Parse(number));

    using var client = new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            cert?.GetCertHashString(HashAlgorithmName.SHA256).Equals(args[1], StringComparison.OrdinalIgnoreCase) == true
    }) { BaseAddress = new Uri($"https://{ip}:9495/"), Timeout = TimeSpan.FromSeconds(15) };
    if (!string.IsNullOrEmpty(token))
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var drivers = await client.GetAsync("drivers");
    Console.WriteLine($"drivers HTTP {(int)drivers.StatusCode}");
    if (!drivers.IsSuccessStatusCode) return 1;
    using var list = JsonDocument.Parse(await drivers.Content.ReadAsStreamAsync());
    foreach (var driver in list.RootElement.EnumerateArray())
        Console.WriteLine($"{driver.GetProperty("driver_name")} {driver.GetProperty("status")}");

    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
    using var response = await client.GetAsync("drivers/logs", HttpCompletionOption.ResponseHeadersRead);
    Console.WriteLine($"logs HTTP {(int)response.StatusCode} {response.Content.Headers.ContentType} {DateTimeOffset.UtcNow:O}");
    if (!response.IsSuccessStatusCode) return 1;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    await using var stream = await response.Content.ReadAsStreamAsync();
    int messages = 0, events = 0, errors = 0, withId = 0;
    long bytes = 0;
    var counts = new Dictionary<string, int>();
    try
    {
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(deadline.Token))
        {
            messages++;
            bytes += Encoding.UTF8.GetByteCount(item.Data);
            if (!string.IsNullOrEmpty(item.EventId)) withId++;
            if (item.EventType != "message" || string.IsNullOrWhiteSpace(item.Data))
            {
                Console.WriteLine($"Control frame: {item.EventType}, length={item.Data.Length}");
                continue;
            }
            try
            {
                using var envelope = JsonDocument.Parse(item.Data);
                var log = envelope.RootElement;
                var name = log.GetProperty("driver_name").GetString() ?? "unknown";
                counts[name] = counts.GetValueOrDefault(name) + 1;
                var match = Regex.Match(log.GetProperty("message").GetString() ?? "",
                    @"^(?:hub emitting event (?<id>[a-fA-F0-9-]{36})|<ZigbeeDevice: (?<id>[a-fA-F0-9-]{36}) [^>]*> emitting event): (?<json>\{.*\})\s*$");
                if (!match.Success) continue;
                var device = ids.GetValueOrDefault(Guid.Parse(match.Groups["id"].Value));
                using var payload = JsonDocument.Parse(match.Groups["json"].Value);
                var e = payload.RootElement;
                var state = e.GetProperty("state");
                var value = state.GetProperty("value");
                var safe = value.ValueKind == JsonValueKind.Number ||
                    value.ToString() is "active" or "inactive" or "open" or "closed" or "on" or "off";
                var unit = state.TryGetProperty("unit", out var u) ? u.ToString() : "";
                var key = $"{e.GetProperty("component_id")}/{e.GetProperty("capability_id")}/{e.GetProperty("attribute_id")}";
                Console.WriteLine($"{log.GetProperty("timestamp")} device={device} {key} {(safe ? value.ToString() : "[other]")} {unit}");
                events++;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                errors++;
                if (errors == 1) Console.WriteLine($"Unparsed frame: {ex.GetType().Name}, length={item.Data.Length}");
            }
        }
        Console.WriteLine("Unexpected end of stream.");
        return 1;
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
    {
        return 0;
    }
    finally
    {
        Console.WriteLine($"End {DateTimeOffset.UtcNow:O} messages={messages} events={events} dataBytes={bytes} errors={errors} withId={withId}");
        foreach (var pair in counts) Console.WriteLine($"{pair.Key}: {pair.Value}");
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error.GetType().Name);
    return 1;
}
