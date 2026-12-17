using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed record OperationsEvent(string Id, string Source, string? Project, string Type,
    DateTimeOffset? SourceTime, DateTimeOffset ObservedAt, string Severity, string Text, string Origin,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EpisodeId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Entity = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyFeedOnly { get; init; }
    internal DateTimeOffset DisplayTime => SourceTime ?? ObservedAt;
}

internal sealed class OperationsActivity
{
    private static readonly IReadOnlyDictionary<string, (string Source, string Label)> SourceNames =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["home"] = ("homeOps", "HomeOps mätvärden"),
            ["weather"] = ("homeOps", "HomeOps väderobservationer"),
            ["forecast"] = ("homeOps", "SMHI:s prognos"),
            ["smartThings"] = ("homeOps", "SmartThings-insamlingen"),
            ["smhi"] = ("homeOps", "SMHI:s stationsinsamling"),
            ["agentController"] = ("agentController", "AgentControllers flödessnapshot"),
            ["agentHistory"] = ("agentController", "AgentControllers körhistorik"),
            ["oddmint"] = ("oddmint", "Oddmint HQ"),
            ["oddmintBusiness"] = ("oddmintBusiness", "Oddmints verksamhetsdata"),
            ["gitLocal"] = ("gitLocal", "Lokal Git-telemetri"),
            ["gitHub"] = ("gitHub", "GitHub"),
            ["windows"] = ("windows", "Windows systemdata"),
            ["codexCapacity"] = ("codexCapacity", "Codex kapacitetsdata"),
            ["codexActivity"] = ("codexActivity", "Codex aktivitetsdata"),
            ["openAiUsage"] = ("openAiUsage", "OpenAI API-statistik"),
            ["wakaTime"] = ("wakaTime", "WakaTime"),
            ["services"] = ("services", "Tjänsteöversikten"),
            ["resident"] = ("resident", "Residents statusexport"),
            ["internet"] = ("internet", "Internetkontrollerna"),
            ["smhiWarnings"] = ("smhiWarnings", "SMHI:s vädervarningar")
        };

    private const int MaxEvents = 4096;
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(15);
    private readonly object _gate = new();
    private readonly Dictionary<string, AvailabilityState> _availability = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OperationsEvent> _events = new(StringComparer.Ordinal);
    private readonly string? _path;
    private readonly ILogger<OperationsActivity> _logger;
    private HashSet<AgentControllerDecision>? _decisions;
    private bool _loaded;
    private bool _dirty;
    private DateTimeOffset? _retryAt;
    private OperationsEvent[] _visible = [];
    private OperationsEvent[] _overview = [];
    private OperationsEvent[] _episodeFeed = [];

    public OperationsActivity(IOptions<OperationsOptions> options, IHostEnvironment environment,
        ILogger<OperationsActivity> logger)
        : this(options.Value.ActivityPath, environment.ContentRootPath, logger)
    {
    }

    internal OperationsActivity(string path, string contentRoot, ILogger<OperationsActivity> logger)
    {
        _logger = logger;
        try
        {
            _path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, contentRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            _logger.LogWarning("The Operations Center activity path is invalid ({FailureType})", exception.GetType().Name);
        }
    }

    internal OperationsEvent[] History(DateTimeOffset now, DateTimeOffset start, DateTimeOffset end)
    {
        lock (_gate)
        {
            Load(now);
            return _events.Values.Where(item => item.DisplayTime >= now - Retention &&
                item.DisplayTime >= start && item.DisplayTime < end).ToArray();
        }
    }

    internal IReadOnlyList<OperationsEvent> Latest(DateTimeOffset now) =>
        Volatile.Read(ref _visible).Where(item => item.DisplayTime >= now - Retention).ToArray();

    internal IReadOnlyList<OperationsEvent> LatestOverview(DateTimeOffset now) =>
        Volatile.Read(ref _overview).Where(item => OverviewSelection.Default.InWindow(item, now)).ToArray();

    internal IReadOnlyList<OperationsEvent> ForEpisodeFeed(DateTimeOffset now) =>
        Volatile.Read(ref _episodeFeed).Where(item => OverviewSelection.Default.InWindow(item, now)).ToArray();

    internal void Observe(string key, string availability, DateTimeOffset observedAt,
        IReadOnlyList<OperationsEvent>? events, IReadOnlyDictionary<string, string>? healthSignals,
        IReadOnlyList<AgentControllerDecision>? decisions = null, bool serverAttention = false)
    {
        lock (_gate)
        {
            Load(observedAt);
            if (events is not null)
            {
                foreach (var item in events.OrderBy(item => item.DisplayTime))
                {
                    Add(item with { LegacyFeedOnly = serverAttention && ReplacedByAttention(item) }, observedAt);
                }
            }

            if (key == "agentController")
            {
                ObserveDecisions(decisions, observedAt);
            }
            Availability(key, availability, observedAt, serverAttention);
            if (healthSignals is not null)
            {
                foreach (var (source, status) in healthSignals)
                {
                    Availability(source, status, observedAt, serverAttention);
                }
            }

            if (_dirty)
            {
                Trim(observedAt);
                UpdateVisible();
                Save(observedAt);
            }
        }
    }

    private void ObserveDecisions(IReadOnlyList<AgentControllerDecision>? decisions, DateTimeOffset now)
    {
        if (decisions is null)
        {
            _decisions = null;
            return;
        }

        var current = decisions.ToHashSet();
        if (_decisions is { } baseline)
        {
            var additions = current.Except(baseline)
                .GroupBy(item => (item.Repository, item.Project, item.Stage));
            foreach (var group in additions)
            {
                var stage = group.Key.Stage == "awaiting_investigation_decision" ? "utredningsbeslut" : "implementationsbeslut";
                var count = group.Count();
                var text = count == 1 ? $"Ett nytt ärende väntar på {stage}." : $"{count} nya ärenden väntar på {stage}.";
                Add(new OperationsEvent($"decision:{group.Key.Repository}:{group.Key.Stage}:{now.UtcTicks}",
                    "agentController", group.Key.Project, "ownerDecisionWaiting", null, now, "info", text, "transition"), now);
            }
        }
        _decisions = current;
    }

    // Preserve producer events for legacy consumers. Overview displays the verified episode transition.
    private static bool ReplacedByAttention(OperationsEvent item) => (item.Source, item.Type) switch
    {
        ("services", "serviceStopped" or "serviceReadinessLost" or "serviceParentExited" or "serviceRecovered") => true,
        ("resident", "instanceUnhealthy" or "instanceRecovered") => true,
        ("internet", "internetOutage" or "internetRecovered") => true,
        ("openAiUsage", "apiCostThreshold") => true,
        _ => false
    };

    private void Availability(string key, string observation, DateTimeOffset now, bool serverAttention)
    {
        if (!SourceNames.TryGetValue(key, out var source))
        {
            return;
        }

        var state = _availability.GetValueOrDefault(key) ?? new AvailabilityState(null, false);
        if (observation is not ("online" or "offline"))
        {
            // An unknown read breaks a sequence of failed observations.
            _availability[key] = state with { PendingOffline = false };
            return;
        }

        if (observation == "offline" && state.Stable != "offline" && !state.PendingOffline)
        {
            _availability[key] = state with { PendingOffline = true };
            return;
        }

        _availability[key] = new AvailabilityState(observation, false);
        if (state.Stable is null || state.Stable == observation)
        {
            return;
        }

        var offline = observation == "offline";
        var type = offline ? "sourceUnavailable" : "sourceRecovered";
        Add(new OperationsEvent($"availability:{key}:{type}:{now.UtcTicks}", source.Source, null,
            type, null, now, offline ? "warning" : "info",
            offline ? $"{source.Label} blev otillgänglig." : $"{source.Label} återhämtade sig.",
            "transition") { LegacyFeedOnly = serverAttention }, now);
    }

    private void Add(OperationsEvent item, DateTimeOffset now)
    {
        if (!IsDisplayable(item, now) || _events.ContainsKey(item.Id))
        {
            return;
        }

        // Keep isolated failure notifications and collapse closely repeated errors from the same category.
        if (item.Severity == "warning" && item.Origin == "event" &&
            _events.Values.Any(existing => existing.Source == item.Source && existing.Project == item.Project &&
                existing.Type == item.Type && existing.Severity == item.Severity &&
                (existing.DisplayTime - item.DisplayTime).Duration() < RepeatWindow))
        {
            return;
        }

        _events.Add(item.Id, item);
        _dirty = true;
    }

    private static bool IsDisplayable(OperationsEvent item, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(item.Id) && item.Id.Length <= 256 &&
        !string.IsNullOrWhiteSpace(item.Text) && item.Text.Length <= 160 &&
        item.DisplayTime >= now - Retention && item.DisplayTime <= now.AddMinutes(2);

    private void Load(DateTimeOffset now)
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (_path is null)
        {
            return;
        }

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaxFileBytes)
            {
                throw new InvalidDataException("Activity file exceeds its size limit.");
            }

            var history = JsonSerializer.Deserialize<OperationsEvent[]>(stream) ?? [];
            foreach (var item in history.Where(item => item is not null && IsDisplayable(item, now))
                         .OrderByDescending(item => item.DisplayTime).Take(MaxEvents))
            {
                _events.TryAdd(item.Id, item);
            }
            UpdateVisible();
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning("Could not read Operations Center activity history ({FailureType})", exception.GetType().Name);
        }
    }

    private void Trim(DateTimeOffset now)
    {
        foreach (var item in _events.Values.Where(item => item.DisplayTime < now - Retention).ToArray())
        {
            _events.Remove(item.Id);
        }

        foreach (var item in _events.Values.OrderByDescending(item => item.DisplayTime).Skip(MaxEvents).ToArray())
        {
            _events.Remove(item.Id);
        }
    }

    private void UpdateVisible()
    {
        var sorted = _events.Values.OrderByDescending(item => item.DisplayTime)
            .ThenByDescending(item => item.ObservedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        Volatile.Write(ref _visible, sorted.Where(item => item.Source is not ("internet" or "smhiWarnings"))
            .Take(6).Select(item => item with { LegacyFeedOnly = false }).ToArray());
        var overview = sorted.Where(OverviewSelection.Default.Includes).ToArray();
        Volatile.Write(ref _overview, overview.Take(128).Select(item => item with { LegacyFeedOnly = false }).ToArray());
        Volatile.Write(ref _episodeFeed, overview.Where(item => !item.LegacyFeedOnly).Take(128).ToArray());
    }

    private void Save(DateTimeOffset now)
    {
        if (_path is null)
        {
            _dirty = false;
            return;
        }
        if (now < _retryAt)
        {
            return;
        }

        var temp = _path + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, _events.Values);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, _path, overwrite: true);
            _dirty = false;
            _retryAt = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _retryAt = now.AddMinutes(1);
            _logger.LogWarning("Could not save Operations Center activity history ({FailureType})", exception.GetType().Name);
        }
    }

    private sealed record AvailabilityState(string? Stable, bool PendingOffline);
}
