using System.Text.Json;
using HomeOps.Api.History;

namespace HomeOps.Api.Operations;

internal static class U1PrintHistory
{
    internal static ActivitySample[] ReadTerminalJobs(JsonElement result, DateTimeOffset observedAt)
    {
        var jobs = OperationsJson.Required(result, "jobs", JsonValueKind.Array);
        return jobs.EnumerateArray().Take(U1Moonraker.HistoryLimit)
            .Select(job => ReadTerminalJob(job, observedAt))
            .OfType<ActivitySample>()
            .OrderBy(job => job.StartedAt)
            .ToArray();
    }

    private static ActivitySample? ReadTerminalJob(JsonElement job, DateTimeOffset observedAt)
    {
        var state = job.Field("status").Text() switch
        {
            "completed" => "completed",
            "cancelled" => "cancelled",
            "error" => "failed",
            "klippy_shutdown" or "klippy_disconnect" or "interrupted" or "server_exit" => "interrupted",
            _ => null
        };
        var file = U1Moonraker.JobFilename(job.Field("filename").Text());
        var started = UnixTime(job.Field("start_time"), observedAt);
        var finished = UnixTime(job.Field("end_time"), observedAt);
        if (state is null || file is null || started is null || finished is null ||
            finished < started || finished > observedAt || finished < observedAt.AddDays(-180))
            return null;

        var materials = U1PrintMaterials.FromMetadata(job.Field("metadata"));
        return new("print", observedAt, state, DurationSeconds: Duration(job.Field("total_duration")),
            LocalName: file, MaterialTypes: materials.Types, MaterialColors: materials.Colors,
            FilamentMm: Filament(job.Field("filament_used")), StartedAt: started, FinishedAt: finished);
    }

    private static DateTimeOffset? UnixTime(JsonElement value, DateTimeOffset observedAt) =>
        value.NumberBetween(1, observedAt.ToUnixTimeSeconds() + 1) is { } seconds
            ? DateTimeOffset.UnixEpoch.AddSeconds(seconds) : null;

    internal static double? Duration(JsonElement value) => value.NumberBetween(0, 31 * 86400);
    internal static double? Filament(JsonElement value) => value.NumberBetween(0, 100_000_000);
}

internal sealed record U1PrintMaterials(string[] Types, string[] Colors)
{
    private const int MaxFilaments = 16;

    internal static U1PrintMaterials FromMetadata(JsonElement data)
    {
        var tools = data.Field("referenced_tools");
        var slots = tools.ValueKind == JsonValueKind.Array
            ? tools.EnumerateArray().Take(MaxFilaments)
                .Select(tool => tool.Count(0, MaxFilaments - 1)).OfType<int>().Distinct().ToArray()
            : [];
        var colors = ReadList(data.Field("filament_colors"));
        if (colors.Length == 0)
            colors = ReadList(data.Field("filament_colour"));
        if (slots.Length == 0 && data.Field("filament_used_mm") is { ValueKind: JsonValueKind.Array } usage)
            slots = usage.EnumerateArray().Take(MaxFilaments).Select((item, index) => (item, index))
                .Where(slot => slot.item.Number() > 0).Select(slot => slot.index).ToArray();
        return new(
            Clean(SelectSlots(ReadList(data.Field("filament_type")), slots), U1Status.Material),
            Clean(SelectSlots(colors, slots), Color));
    }

    internal static U1PrintMaterials FromStatus(U1Status status)
    {
        var tools = status.UsedToolSlots.Select(slot => status.Tools[slot]).ToArray();
        return new(Clean(tools.Select(tool => tool.Material), U1Status.Material),
            Clean(tools.Select(tool => tool.Color), Color));
    }

    private static string?[] ReadList(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Take(MaxFilaments).Select(item => item.Text()).ToArray();
        if (value.Text() is not { Length: > 0 and <= 512 } text)
            return [];
        if (text[0] != '[')
            return text.Split([',', ';'], MaxFilaments + 1).Take(MaxFilaments).ToArray();

        // Moonraker can encode multiple filament types as JSON within a string.
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 2 });
            return ReadList(document.RootElement);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<string?> SelectSlots(string?[] values, int[] slots) =>
        slots.Length > 0 && slots.All(slot => slot < values.Length)
            ? slots.Select(slot => values[slot]) : values;

    private static string[] Clean(IEnumerable<string?> values, Func<string?, string?> parse) =>
        values.Select(parse).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string? Color(string? color) =>
        color?.Trim() is { Length: 7 } value && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit)
            ? value.ToUpperInvariant() : null;
}
