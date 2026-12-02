using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal sealed record DisplayManagedSettings(
    string? Profile,
    string? ListenAddress,
    int Port,
    string? ReceiverAddress,
    string? ReceiverId,
    string? ReceiverName,
    string? SensorDeviceId = null,
    string? SensorPointKey = null,
    int OffDelaySeconds = 1800)
{
    internal static DisplayManagedSettings Read(IConfiguration section) => new(
        section["Profile"], section["ListenAddress"], ReadInteger(section["Port"], 0),
        section["ReceiverAddress"], section["Controller:ReceiverId"], section["Controller:ReceiverName"],
        EmptyToNull(section["Presence:SensorDeviceId"]), EmptyToNull(section["Presence:SensorPointKey"]),
        ReadInteger(section["Presence:OffDelaySeconds"], 1800));

    internal string? Validate(bool requireMotionSensor, bool requireAssistantName)
    {
        if (PhysicalDisplayProfile.Find(Profile) is null)
            return "Select a supported physical display profile.";

        if (new PhysicalDisplayOptions
            {
                ListenAddress = ListenAddress,
                ReceiverAddress = ReceiverAddress,
                Port = Port
            }.Network() is null)
        {
            return "Use distinct private IPv4 addresses for the listener and Chromecast, and a port from 1 to 65535.";
        }

        if (!IsUuid(ReceiverId))
            return "Enter the verified Chromecast UUID.";

        if (ReceiverName is not { Length: > 0 and <= 100 } name || name != name.Trim() || name.StartsWith('-') || name.Any(char.IsControl) ||
            requireAssistantName && !IsAssistantName(name))
        {
            return requireAssistantName
                ? "Enter the exact Chromecast name with letters, numbers, single spaces or hyphens, up to 64 characters."
                : "Enter the exact Chromecast name, up to 100 characters.";
        }

        if ((requireMotionSensor || SensorDeviceId is not null || SensorPointKey is not null) &&
            (!IsUuid(SensorDeviceId) || !DisplayPresenceOptions.IsMotionPoint(SensorPointKey)))
        {
            return "Select a SmartThings motion sensor and point.";
        }

        return OffDelaySeconds is < 1 or > 86_400 ? "Enter an off-delay of 1 to 86400 seconds." : null;
    }

    internal IEnumerable<KeyValuePair<string, string?>> Overrides()
    {
        var prefix = PhysicalDisplayOptions.Section + ":";
        yield return new(prefix + "Profile", Profile);
        yield return new(prefix + "ListenAddress", ListenAddress);
        yield return new(prefix + "Port", Port.ToString(CultureInfo.InvariantCulture));
        yield return new(prefix + "ReceiverAddress", ReceiverAddress);
        yield return new(prefix + "Controller:ReceiverId", ReceiverId);
        yield return new(prefix + "Controller:ReceiverName", ReceiverName);
        yield return new(prefix + "Presence:SensorDeviceId", SensorDeviceId);
        yield return new(prefix + "Presence:SensorPointKey", SensorPointKey);
        yield return new(prefix + "Presence:OffDelaySeconds", OffDelaySeconds.ToString(CultureInfo.InvariantCulture));
    }

    private static bool IsUuid(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;

    private static bool IsAssistantName(string name)
    {
        var characters = name.EnumerateRunes().ToArray();
        return characters.Length <= 64 && IsNameLetterOrNumber(characters[0]) &&
            IsNameLetterOrNumber(characters[^1]) && !name.Contains("  ", StringComparison.Ordinal) &&
            characters.All(character => IsNameLetterOrNumber(character) || character.Value is ' ' or '-');
    }

    private static bool IsNameLetterOrNumber(Rune character) => Rune.IsLetterOrDigit(character) ||
        Rune.GetUnicodeCategory(character) is UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static int ReadInteger(string? value, int fallback) =>
        value is null ? fallback : int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
}

internal sealed record DisplayManagementSlot(string Id, string Name, bool Active, DisplayManagedSettings Settings,
    DisplayManagedSettings? LiveSettings, bool RestartRequired);

internal sealed record DisplayManagementCatalog(string? ActiveId, IReadOnlyList<DisplayManagementSlot> Displays,
    IReadOnlyList<DisplayManagementProfile> Profiles, string ConfigurationState);

internal sealed record DisplayManagementProfile(string Id, string Name);

internal sealed record DisplayConfigurationSaveResult(string Outcome, bool RestartRequired, string? Message = null);

internal sealed class DisplayManagementConfiguration
{
    internal const string DefaultId = "default";
    internal const int MaximumSlots = 16;
    private const int Version = 1;
    private const int MaximumBytes = 32 * 1024;
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    private static readonly KeyValuePair<string, string?>[] DisabledOverrides =
    [
        new(PhysicalDisplayOptions.Section + ":Enabled", "false"),
        new(PhysicalDisplayControllerOptions.Section + ":Enabled", "false"),
        new(DisplayPresenceOptions.Section + ":Enabled", "false")
    ];

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly bool _requiresSensor;
    private readonly bool _requiresAssistantName;
    private readonly string _configurationState;
    private readonly IReadOnlyDictionary<string, DisplayManagedSettings> _bootstrapSlots;
    private readonly IReadOnlyDictionary<string, string> _slotNames;
    private readonly DisplayManagedSettings? _liveSettings;
    private Dictionary<string, DisplayManagedSettings> _saved;

    private DisplayManagementConfiguration(string? file, IConfiguration section,
        IReadOnlyDictionary<string, DisplayManagedSettings> slots, IReadOnlyDictionary<string, string> names)
    {
        _file = file;
        _bootstrapSlots = slots;
        _slotNames = names;
        _requiresSensor = bool.TryParse(section["Presence:Enabled"], out var presence) && presence;
        _requiresAssistantName = bool.TryParse(section["Power:Enabled"], out var power) && power;

        var active = section["ActiveDisplayId"] ?? DefaultId;
        ActiveId = slots.ContainsKey(active) ? active : null;
        (_saved, var storageState) = ReadManagedFile(file);
        // Keep unknown slots dormant if they are temporarily absent from trusted host configuration.
        if (storageState != "ready" || ActiveId is null)
        {
            _configurationState = storageState != "ready" ? storageState : "invalid-active-display";
            StartupOverrides = DisabledOverrides;
            return;
        }

        var effective = _saved.GetValueOrDefault(active, slots[active]);
        // A legacy installation without edits retains the pre-existing startup and validation semantics.
        if (active == DefaultId && !_saved.ContainsKey(active))
        {
            _configurationState = "ready";
            _liveSettings = effective;
            StartupOverrides = [];
            return;
        }

        if (effective.Validate(_requiresSensor, _requiresAssistantName) is not null)
        {
            _configurationState = "invalid-active-settings";
            StartupOverrides = DisabledOverrides;
            return;
        }

        _configurationState = "ready";
        _liveSettings = effective;
        StartupOverrides = effective.Overrides().ToArray();
    }

    internal string? ActiveId { get; }
    internal IEnumerable<KeyValuePair<string, string?>> StartupOverrides { get; }

    internal static DisplayManagementConfiguration Load(IConfiguration bootstrap, string? stateRoot = null)
    {
        var root = stateRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        var file = Path.IsPathFullyQualified(root)
            ? Path.Combine(root, "BQ", "HomeOps", "PhysicalDisplay", "configuration.v1.json")
            : null;
        var section = bootstrap.GetSection(PhysicalDisplayOptions.Section);
        var slots = new Dictionary<string, DisplayManagedSettings>(StringComparer.Ordinal)
        {
            [DefaultId] = DisplayManagedSettings.Read(section)
        };
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var child in section.GetSection("Devices").GetChildren())
        {
            if (slots.Count == MaximumSlots)
                break;
            if (child.Key == DefaultId || !ValidSlotId(child.Key))
                continue;
            slots.Add(child.Key, DisplayManagedSettings.Read(child));
            if (child["Name"] is { Length: > 0 and <= 100 } name && !name.Any(char.IsControl))
                names.Add(child.Key, name);
        }

        return new(file, section, slots, names);
    }

    internal DisplayManagementCatalog Catalog()
    {
        lock (_gate)
        {
            var displays = _bootstrapSlots.Select(pair =>
            {
                var active = pair.Key == ActiveId;
                var settings = _saved.GetValueOrDefault(pair.Key, pair.Value);
                var name = _slotNames.GetValueOrDefault(pair.Key) ??
                    (string.IsNullOrWhiteSpace(settings.ReceiverName) ? pair.Key : settings.ReceiverName);
                return new DisplayManagementSlot(pair.Key, name, active, settings, active ? _liveSettings : null,
                    active && settings != _liveSettings);
            }).OrderByDescending(slot => slot.Active).ThenBy(slot => slot.Id, StringComparer.Ordinal).ToArray();
            return new(ActiveId, displays, PhysicalDisplayProfile.Registered, _configurationState);
        }
    }

    internal bool RequiresMotionSensor(string id) => _bootstrapSlots.ContainsKey(id) && _requiresSensor;

    internal DisplayConfigurationSaveResult Save(string id, DisplayManagedSettings settings)
    {
        lock (_gate)
        {
            if (!_bootstrapSlots.TryGetValue(id, out var bootstrap))
                return new("unknown-display", false, "Select a configured display.");

            if (_file is null || _configurationState is "invalid-store" or "store-unavailable")
                return new("store-unavailable", id == ActiveId && _saved.GetValueOrDefault(id, bootstrap) != _liveSettings,
                    "The display settings store is unavailable. Check the service owner's local display configuration.");

            var pending = _saved.GetValueOrDefault(id, bootstrap);
            if (settings.Validate(_requiresSensor, _requiresAssistantName) is { } validationError)
                return new("invalid-settings", id == ActiveId && pending != _liveSettings, validationError);

            if (settings == pending && (_liveSettings is not null || id != ActiveId))
                return new("unchanged", id == ActiveId && pending != _liveSettings);

            var updated = new Dictionary<string, DisplayManagedSettings>(_saved, StringComparer.Ordinal);
            if (settings == bootstrap)
                updated.Remove(id);
            else
                updated[id] = settings;

            if (!TryWriteManagedFile(_file, updated))
                return new("store-unavailable", id == ActiveId && pending != _liveSettings, "Could not save display settings.");

            _saved = updated;
            return new("saved", id == ActiveId && settings != _liveSettings);
        }
    }

    private static bool ValidSlotId(string? id) => id is { Length: > 0 and <= 32 } && char.IsAsciiLetterOrDigit(id[0]) &&
        id.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    private static (Dictionary<string, DisplayManagedSettings> Settings, string State) ReadManagedFile(string? file)
    {
        if (file is null)
            return ([], "store-unavailable");

        try
        {
            using var stream = File.OpenRead(file);
            var buffer = new byte[MaximumBytes + 1];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var stored = count <= MaximumBytes ? JsonSerializer.Deserialize<StoredSettings>(buffer.AsSpan(0, count), StoredJson) : null;
            if (stored is { Version: Version, Displays.Count: <= MaximumSlots } &&
                stored.Displays.All(entry => ValidSlotId(entry.Key) &&
                    entry.Value is not null && entry.Value.Validate(requireMotionSensor: false, requireAssistantName: false) is null))
            {
                return (new(stored.Displays, StringComparer.Ordinal), "ready");
            }

            return ([], "invalid-store");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return ([], "ready");
        }
        catch (JsonException)
        {
            return ([], "invalid-store");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ([], "store-unavailable");
        }
    }

    private static bool TryWriteManagedFile(string file, Dictionary<string, DisplayManagedSettings> settings)
    {
        if (settings.Count > MaximumSlots)
            return false;

        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new StoredSettings(Version, settings), StoredJson);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed record StoredSettings(int Version, Dictionary<string, DisplayManagedSettings> Displays);
}
