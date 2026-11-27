using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed partial class OddmintOperationsSource(
    IOptions<OperationsOptions> settings,
    IHttpClientFactory clients,
    TimeProvider timeProvider) : IOperationsSource
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private readonly UrlOperationsSourceOptions options = settings.Value.Oddmint;

    public string Key => "oddmint";
    public OperationsSourceOptions Options => options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Url))
        {
            return new(null, null);
        }

        if (!Uri.TryCreate(options.Url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("Oddmint state requires an HTTP(S) URL without credentials.");
        }

        using var client = clients.CreateClient("OperationsOddmint");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new InvalidDataException("Oddmint HQ response exceeds the size limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new InvalidDataException("Oddmint HQ response exceeds the size limit.");
            }

            buffer.Write(chunk, 0, read);
        }

        using var snapshot = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        return Project(snapshot.RootElement, timeProvider.GetUtcNow());
    }

    internal static OperationsReading Project(JsonElement snapshot, DateTimeOffset now)
    {
        var observedAt = OperationsJson.ObservationTime(snapshot, "utc", now);
        var oddtime = OperationsJson.RequiredText(snapshot, "oddtime", maxLength: 40);
        if (!IsOddtime(oddtime))
        {
            throw new InvalidDataException("Invalid Oddmint clock.");
        }

        var demo = BooleanValue(snapshot, "isDemo")
            ?? throw new InvalidDataException("Oddmint HQ state is missing its demo indicator.");
        var mode = StringValue(snapshot, "mode") switch
        {
            "Manual" => "manual",
            "Assisted" => "assisted",
            "Autonomous" => "autonomous",
            _ => null
        };
        var schedule = StringValue(snapshot, "schedule") switch
        {
            "Arbetstid" => "Arbetstid",
            "Förmiddagsrast" => "Förmiddagsrast",
            "Lunch" => "Lunch",
            "Eftermiddagsrast" => "Eftermiddagsrast",
            _ => null
        };

        OddmintStaff[] staff = [];
        int? activeCount = null;
        int? queuedCount = null;
        if (!demo)
        {
            var agents = OperationsJson.Required(snapshot, "agents", JsonValueKind.Array);
            var monaBusy = BooleanValue(snapshot, "isMonaBusy");
            staff = agents.EnumerateArray().Select(agent => StaffStatus(agent, monaBusy)).ToArray();
            activeCount = staff.All(member => member.Status != "unknown")
                ? staff.Count(member => member.Status == "active")
                : null;
            queuedCount = snapshot.TryGetProperty("queue", out var queue) && queue.ValueKind == JsonValueKind.Array
                ? queue.GetArrayLength()
                : null;
        }

        var data = new OddmintData(oddtime, mode, schedule, demo, activeCount, queuedCount, staff);
        var changeKey = JsonSerializer.Serialize(new { mode, schedule, demo, activeCount, queuedCount, staff });
        return new(data, observedAt, ChangeKey: changeKey, Events: demo ? null : ProjectActivity(snapshot, staff, now));
    }

    private static IReadOnlyList<OperationsEvent> ProjectActivity(JsonElement snapshot, OddmintStaff[] staff, DateTimeOffset now)
    {
        if (!snapshot.TryGetProperty("activity", out var activity) || activity.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var events = new List<OperationsEvent>();
        foreach (var row in activity.EnumerateArray().Take(12))
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var guid) ||
                !row.TryGetProperty("createdAt", out var createdAt) || createdAt.ValueKind != JsonValueKind.String ||
                !createdAt.TryGetDateTimeOffset(out var time) || time > now.AddMinutes(2))
            {
                continue;
            }

            var role = StringValue(row, "role");
            var member = staff.FirstOrDefault(person => person.Role == role)?.Name ?? "En medarbetare";
            var (type, message, severity) = StringValue(row, "type") switch
            {
                "RunStarted" or "ResearchStarted" => ("workStarted", $"{member} påbörjade ett uppdrag.", "info"),
                "RunCompleted" => ("workCompleted", $"{member} slutförde ett uppdrag.", "info"),
                "RunFailed" => ("workFailed", $"{member}s uppdrag misslyckades.", "warning"),
                _ => (null, null, null)
            };
            if (type is not null)
            {
                events.Add(new OperationsEvent($"oddmint:{guid:D}", "oddmint", null, type,
                    time, now, severity!, message!, "event"));
            }
        }
        return events;
    }

    private static OddmintStaff StaffStatus(JsonElement agent, bool? monaBusy)
    {
        var name = OperationsJson.RequiredText(agent, "name", maxLength: 40);
        var role = OperationsJson.RequiredText(agent, "role", maxLength: 40);
        var isMona = role == "CEO";
        var status = StringValue(agent, "workStatus") switch
        {
            "Running" => "active",
            _ when isMona && monaBusy == true => "active",
            _ when isMona && monaBusy is null => "unknown",
            "Queued" => "queued",
            "Completed" or "Failed" or "Canceled" => "idle",
            _ when agent.TryGetProperty("workStatus", out var workStatus) && workStatus.ValueKind == JsonValueKind.Null => "idle",
            _ => "unknown"
        };
        return new(name, role, status);
    }

    private static string? StringValue(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? BooleanValue(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    internal static bool IsOddtime(string value) => OddtimePattern().IsMatch(value);

    [GeneratedRegex(@"\A[0-9]{6}-[0-9]{2}-[0-9]{2} [0-5]:[0-9]:[0-5][0-9] Oddtime\z", RegexOptions.CultureInvariant)]
    private static partial Regex OddtimePattern();
}

internal sealed record OddmintData(string Oddtime, string? Mode, string? Schedule, bool IsDemo, int? ActiveCount,
    int? QueuedCount, IReadOnlyList<OddmintStaff> Staff);

internal sealed record OddmintStaff(string Name, string Role, string Status);
