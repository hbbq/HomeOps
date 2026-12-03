using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class U1Moonraker(HttpClient client, Uri origin, string? apiKey)
{
    internal const int MaxThumbnailBytes = 512 * 1024;
    internal const int MaxThumbnailDimension = 1024;
    private const int MaxPlanBytes = 16 * 1024 * 1024;
    private const int MaxJsonBytes = 128 * 1024;
    internal static readonly string[] Extruders = ["extruder", "extruder1", "extruder2", "extruder3"];

    private static readonly (string Name, string Fields)[] StatusFields =
    [
        ("print_stats", "filename,state,total_duration,info,exception"),
        ("virtual_sdcard", "is_active,progress,file_position,file_size"),
        ("display_status", "progress"),
        ("machine_state_manager", "main_state,action_code"),
        ("print_task_config", "auto_bed_leveling,flow_calibrate,flow_calib_extruders,shaper_calibrate,filament_type,filament_color_rgba,filament_exist,extruders_used,auto_replenish_filament,extruders_replenished"),
        ("bed_mesh", "progress"),
        ("pause_resume", "is_paused"),
        ("toolhead", "extruder"),
        ("webhooks", "state"),
        ("gcode_move", "speed_factor"),
        ("exception_manager", "exceptions"),
        ("heater_bed", "temperature,target"),
        ("extruder", "temperature,target,state,activating_move"),
        ("extruder1", "temperature,target,state,activating_move"),
        ("extruder2", "temperature,target,state,activating_move"),
        ("extruder3", "temperature,target,state,activating_move"),
        ("filament_detect", "info")
    ];

    internal static Uri? ParseOrigin(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath == "/" &&
        string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && !string.IsNullOrEmpty(uri.Host)
            ? uri : null;

    internal async Task<string> DiscoverAsync(CancellationToken token)
    {
        var result = await ReadJsonAsync("/printer/objects/list", token);
        var objects = result.Field("objects");
        if (objects.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Moonraker did not return a printer object list.");

        var advertised = objects.EnumerateArray().Select(value => value.Text()).ToHashSet(StringComparer.Ordinal);
        if (!advertised.Contains("print_stats"))
            throw new InvalidDataException("Moonraker did not advertise print statistics.");

        return string.Join("&", StatusFields.Where(item => advertised.Contains(item.Name))
            .Select(item => item.Name + "=" + item.Fields));
    }

    internal Task<JsonElement> StatusAsync(string query, CancellationToken token) =>
        ReadJsonAsync("/printer/objects/query?" + query, token);

    internal Task<JsonElement> MetadataAsync(string file, CancellationToken token) =>
        ReadJsonAsync("/server/files/metadata?filename=" + Uri.EscapeDataString(file), token);

    internal Task<byte[]> ThumbnailAsync(string path, CancellationToken token) =>
        ReadBytesAsync("/server/files/gcodes/" + path, ["image/png"], MaxThumbnailBytes, token);

    internal async Task<U1M73Profile?> ReadPlanAsync(U1FileMetadata metadata, CancellationToken token)
    {
        if (metadata.Slicer is not ("SnapmakerOrca" or "OrcaSlicer") || metadata.EstimatedSeconds is not > 0 ||
            metadata.Size is not (> 0 and <= MaxPlanBytes) || metadata.Modified is null && metadata.Uuid is null ||
            MediaPath(metadata.File) is not { } file || !file.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase))
            return null;

        var path = string.Join("/", file.Split('/').Select(Uri.EscapeDataString));
        var bytes = await ReadBytesAsync("/server/files/gcodes/" + path,
            ["application/octet-stream", "application/x-gcode", "text/x-gcode", "text/plain"],
            (int)metadata.Size.Value, token);
        if (bytes.Length != metadata.Size)
            throw new InvalidDataException("Moonraker G-code did not match the job file size.");

        var confirmed = U1FileMetadata.Read(await MetadataAsync(file, token), file, metadata.ObservedAt);
        if (confirmed.Size != metadata.Size || confirmed.Modified != metadata.Modified || confirmed.Uuid != metadata.Uuid ||
            confirmed.Slicer != metadata.Slicer || confirmed.EstimatedSeconds != metadata.EstimatedSeconds ||
            confirmed.EndByte != metadata.EndByte || confirmed.Layers != metadata.Layers)
            throw new InvalidDataException("Moonraker G-code metadata changed during the read.");

        return U1M73Profile.Read(bytes);
    }

    private async Task<JsonElement> ReadJsonAsync(string path, CancellationToken token)
    {
        var bytes = await ReadBytesAsync(path, ["application/json"], MaxJsonBytes, token);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        return OperationsJson.Required(document.RootElement, "result", JsonValueKind.Object).Clone();
    }

    private async Task<byte[]> ReadBytesAsync(string path, string[] mediaTypes, int limit, CancellationToken token)
    {
        var uri = new Uri(origin, path);
        if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), origin.GetLeftPart(UriPartial.Authority),
            StringComparison.Ordinal))
            throw new InvalidDataException("Moonraker URI left the configured origin.");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var mediaType in mediaTypes)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Add("X-Api-Key", apiKey);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (!mediaTypes.Contains(response.Content.Headers.ContentType?.MediaType, StringComparer.OrdinalIgnoreCase) ||
            response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("Moonraker response violated the type or size limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0) return output.ToArray();
            if (output.Length + count > limit)
                throw new InvalidDataException("Moonraker response exceeded the size limit.");
            output.Write(buffer, 0, count);
        }
    }

    internal static string? JobFilename(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl) &&
        value.Split('/').All(segment => segment is not ("" or "." or "..")) ? value : null;

    private static string? MediaPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || value.Any(c =>
            char.IsControl(c) || c is '\\' or ':' or '%' or '?' or '#'))
            return null;
        return value.Split('/').All(segment => segment.Trim() == segment && segment is not ("" or "." or ".."))
            ? value : null;
    }

    internal static string? ThumbnailPath(string file, string? relative)
    {
        if (MediaPath(file) is null || MediaPath(relative) is not { } path ||
            !path.StartsWith(".thumbs/", StringComparison.Ordinal) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return null;

        var slash = file.LastIndexOf('/');
        var directory = slash < 0 ? "" : file[..(slash + 1)];
        var stem = Path.GetFileNameWithoutExtension(file);
        var filename = path[(path.LastIndexOf('/') + 1)..];
        if (!filename.StartsWith(stem + "-", StringComparison.Ordinal) &&
            !string.Equals(filename, stem + ".png", StringComparison.OrdinalIgnoreCase))
            return null;

        // Snapmaker's Moonraker stores nested jobs under root .thumbs/<job directory>/.
        // Accept conventional directory-relative thumbnails when metadata contains only the basename.
        var resolved = path == ".thumbs/" + directory + filename ? path :
            path == ".thumbs/" + filename ? directory + path : null;
        return resolved is null ? null : string.Join("/", resolved.Split('/').Select(Uri.EscapeDataString));
    }
}

internal sealed record U1FileMetadata(string File, long? Size, double? Modified, string? Uuid, string? Slicer,
    double? EstimatedSeconds, int? Layers, long? EndByte, string? ThumbnailPath, DateTimeOffset ObservedAt)
{
    internal static U1FileMetadata Read(JsonElement data, string file, DateTimeOffset observedAt)
    {
        if (!string.Equals(data.Field("filename").Text(), file, StringComparison.Ordinal))
            throw new InvalidDataException("Moonraker metadata did not match the requested filename.");

        var size = data.Field("size").PositiveInteger();
        var end = data.Field("gcode_end_byte").PositiveInteger();
        var thumbnails = data.Field("thumbnails");
        var path = thumbnails.ValueKind == JsonValueKind.Array ? thumbnails.EnumerateArray().Take(32)
            .Select(thumbnail => new
            {
                Path = U1Moonraker.ThumbnailPath(file, thumbnail.Field("relative_path").Text()),
                Size = thumbnail.Field("size").PositiveInteger(),
                Width = thumbnail.Field("width").PositiveInteger(),
                Height = thumbnail.Field("height").PositiveInteger()
            })
            .Where(item => item.Path is not null &&
                item.Size is null or <= U1Moonraker.MaxThumbnailBytes &&
                item.Width is null or <= U1Moonraker.MaxThumbnailDimension &&
                item.Height is null or <= U1Moonraker.MaxThumbnailDimension)
            .OrderByDescending(item => (item.Width ?? 0) * (item.Height ?? 0))
            .FirstOrDefault()?.Path : null;
        return new(file, size, data.Field("modified").Number(), U1Json.SafeText(data.Field("uuid").Text(), 100),
            data.Field("slicer").Text() is "SnapmakerOrca" or "OrcaSlicer" ? data.Field("slicer").Text() : null,
            data.Field("estimated_time").NumberBetween(1, 31 * 86400), data.Field("layer_count").Count(1),
            size is > 0 && end <= size ? end : null, path, observedAt);
    }

    internal U1ThumbnailIdentity? ThumbnailIdentity(string runId) =>
        ThumbnailPath is { } path ? new(File, Size, Modified, Uuid, path,
            Size.HasValue && (Modified.HasValue || Uuid is not null) ? null : runId) : null;
}

internal sealed record U1ThumbnailIdentity(string File, long? Size, double? Modified, string? Uuid, string Path, string? RunId);
internal sealed record U1Thumbnail(byte[] Content, string ContentType);

internal sealed class U1ThumbnailCache(TimeProvider clock)
{
    internal const string PathPrefix = "/api/operations/snapmaker-u1/thumbnail/";
    private const int MaxItems = 4;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private sealed record Entry(U1ThumbnailIdentity Identity, U1Thumbnail Thumbnail, DateTimeOffset ExpiresAt);

    internal U1Thumbnail? Get(string token)
    {
        if (token.Length != 32 || token.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            return null;
        lock (_gate)
            return _entries.TryGetValue(token, out var entry) && entry.ExpiresAt > clock.GetUtcNow() ? entry.Thumbnail : null;
    }

    internal string? Use(U1ThumbnailIdentity identity)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var existing = _entries.FirstOrDefault(item => item.Value.Identity == identity && item.Value.ExpiresAt > now);
            if (existing.Key is null) return null;
            _entries[existing.Key] = existing.Value with { ExpiresAt = now + Retention };
            return existing.Key;
        }
    }

    internal string? Store(U1ThumbnailIdentity identity, byte[] png)
    {
        if (!IsBoundedPng(png)) return null;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var expired in _entries.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToArray())
                _entries.Remove(expired);
            if (_entries.Count >= MaxItems)
                _entries.Remove(_entries.MinBy(item => item.Value.ExpiresAt).Key);
            var token = Guid.NewGuid().ToString("N");
            _entries[token] = new(identity, new(png, "image/png"), now + Retention);
            return token;
        }
    }

    // Only the verified PNG thumbnail format is served. Keep the image and the decoded dimensions bounded.
    private static bool IsBoundedPng(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (bytes.Length is < 57 or > U1Moonraker.MaxThumbnailBytes || !bytes.StartsWith(signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) is 0 or > U1Moonraker.MaxThumbnailDimension ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) is 0 or > U1Moonraker.MaxThumbnailDimension ||
            bytes[24] is not (1 or 2 or 4 or 8 or 16) || bytes[25] is not (0 or 2 or 3 or 4 or 6) ||
            bytes[26] != 0 || bytes[27] != 0 || bytes[28] > 1)
            return false;

        var foundImageData = false;
        for (var offset = 33; offset + 12 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]);
            if (length > bytes.Length - offset - 12) return false;
            var kind = bytes.Slice(offset + 4, 4);
            offset += (int)length + 12;
            if (kind.SequenceEqual("IDAT"u8) && length > 0) foundImageData = true;
            if (kind.SequenceEqual("IEND"u8))
                return foundImageData && length == 0 && offset == bytes.Length;
        }
        return false;
    }
}

internal static class U1Json
{
    internal static JsonElement Field(this JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var result) ? result : default;

    internal static JsonElement At(this JsonElement list, int index) =>
        list.ValueKind == JsonValueKind.Array && index >= 0 && index < list.GetArrayLength() ? list[index] : default;

    internal static string? Text(this JsonElement item) =>
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    internal static double? Number(this JsonElement item) =>
        item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    internal static double? NumberBetween(this JsonElement item, double min, double max) =>
        item.Number() is { } number && number >= min && number <= max ? number : null;

    internal static int? Count(this JsonElement item, int min = 0, int max = 100_000) =>
        item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var count) && count >= min && count <= max ? count : null;

    internal static long? PositiveInteger(this JsonElement item) => item.NumberInt64(1);

    internal static long? NumberInt64(this JsonElement item, long min = 0, long max = long.MaxValue) =>
        item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var count) && count >= min && count <= max ? count : null;

    internal static bool? Boolean(this JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    internal static string? SafeText(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var safe = string.Concat(value.EnumerateRunes().Take(limit)
            .Where(rune => System.Text.Rune.GetUnicodeCategory(rune) is not
                (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format))
            .Select(rune => rune.ToString())).Trim();
        return safe.Length > 0 ? safe : null;
    }
}
