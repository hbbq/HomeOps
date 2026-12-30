using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class AttentionEngine
{
    private readonly object _writer = new();
    private readonly AttentionStore _store;
    private readonly TimeSpan _retention;
    private AttentionCheckpoint _working;
    private sealed record Published(AttentionCheckpoint State, OperationsEvent[] Events);
    private volatile Published _published;
    private bool _eventsDirty;
    private volatile bool _storageHealthy;
    private bool _loaded;
    private DateTimeOffset? _retryAt;

    public AttentionEngine(IOptions<OperationsOptions> options, IHostEnvironment environment, ILogger<AttentionEngine> logger)
        : this(ResolvePath(options.Value.AttentionPath, environment.ContentRootPath),
            options.Value.AttentionRetentionDays, logger) { }

    internal AttentionEngine(string? path, int retentionDays, ILogger<AttentionEngine> logger)
    {
        _store = new(path, logger);
        _retention = TimeSpan.FromDays(Math.Clamp(retentionDays, 1, 3650));
        _loaded = _store.TryLoad(out _working);
        _published = new(_working, BuildEvents(_working));
        _storageHealthy = _loaded;
    }

    private static string? ResolvePath(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path, root); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    // A batch describes one collector result. Only this entry point can advance lifecycle state.
    internal void Apply(string source, DateTimeOffset attempt, IReadOnlyList<AttentionObservation> observations)
    {
        lock (_writer)
        {
            attempt = attempt.ToUniversalTime();
            if (!_loaded)
            {
                if (attempt < _retryAt) return;
                _loaded = _store.TryLoad(out _working);
                if (!_loaded)
                {
                    _retryAt = attempt.AddMinutes(1);
                    return;
                }
                _published = new(_working, BuildEvents(_working));
                _storageHealthy = true;
                _retryAt = null;
            }

            if (!_working.Attempts.TryGetValue(source, out var previousAttempt) || attempt >= previousAttempt)
                Update(source, attempt, observations);

            if (ReferenceEquals(_working, _published.State) || attempt < _retryAt) return;
            if (_store.TrySave(_working))
            {
                _published = new(_working, _eventsDirty ? BuildEvents(_working) : _published.Events);
                _eventsDirty = false;
                _storageHealthy = true;
                _retryAt = null;
            }
            else
            {
                _storageHealthy = false;
                _retryAt = attempt.AddSeconds(10);
            }
        }
    }

    private void Update(string source, DateTimeOffset attempt, IReadOnlyList<AttentionObservation> batch)
    {
        var entries = new Dictionary<string, AttentionEntry>(_working.Entries);
        var closed = _working.Closed.Where(episode => episode.RecoveredAt >= attempt - _retention).ToList();
        bool changed = closed.Count != _working.Closed.Count;
        _eventsDirty |= changed;
        var seen = new HashSet<string>();
        var defaults = new Dictionary<string, AttentionObservation>();
        string missingCoverage = "unevaluable";
        foreach (var item in batch)
        {
            if (item.Source != source) throw new ArgumentException("Batch contains observations from another source.");
            var observation = item with { Marker = item.Marker.ToUniversalTime(), SourceTime = item.SourceTime?.ToUniversalTime() };
            if (observation.Entity == "*") defaults[observation.Rule] = observation;
            if (observation.Rule == "source" && observation.Coverage is "unavailable" or "stale" or "notApplicable")
                missingCoverage = observation.Coverage;
            if (seen.Add(observation.Id)) Observe(observation, present: true);
        }

        foreach (var (id, entry) in _working.Entries)
        {
            if (entry.Observation.Source != source || seen.Contains(id)) continue;
            // Only an explicitly complete enumeration can establish that an earlier entity is now absent.
            var old = entry.Observation;
            defaults.TryGetValue(old.Rule, out var template);
            if (entry.Active is null && entry.Pending is null &&
                (template is { Signal: "good", Coverage: "fresh" } && template.Marker >= entry.LastValidAt ||
                    attempt - (entry.LastPresentAt ?? old.Marker) > _retention))
            {
                entries.Remove(id);
                changed = true;
                continue;
            }
            if (template is not null)
                Observe(old with { Marker = template.Marker, Signal = template.Signal, Coverage = template.Coverage,
                    FreshFor = template.FreshFor, SourceTime = null, Samples = template.Samples,
                    Duration = template.Duration, MaxGap = template.MaxGap });
            else
                Observe(old with { Marker = attempt, Signal = "unknown", Coverage = missingCoverage, SourceTime = null });
        }

        if (changed)
        {
            var attempts = new Dictionary<string, DateTimeOffset>(_working.Attempts) { [source] = attempt };
            _working = new(1, entries, attempts, closed);
        }

        void Observe(AttentionObservation observation, bool present = false)
        {
            entries.TryGetValue(observation.Id, out var old);
            // A complete enumeration already covered every entity at its watermark.
            if (old is null && present && observation.Entity != "*")
            {
                var defaultId = (observation with { Entity = "*" }).Id;
                if (_working.Entries.TryGetValue(defaultId, out var membership) &&
                    membership.Observation.Signal == "good" && observation.Marker <= membership.LastValidAt) return;
            }
            var next = Advance(old, observation, attempt, closed);
            if (next is not null && !ReferenceEquals(next, old))
                next = next with { LastPresentAt = present ? observation.Marker : old?.LastPresentAt ?? old?.Observation.Marker };
            if (next is null || next == old) return;
            if (old?.Active?.Opening.EpisodeId != next.Active?.Opening.EpisodeId) _eventsDirty = true;
            entries[observation.Id] = next;
            changed = true;
        }
    }

    private static AttentionEntry? Advance(AttentionEntry? previous, AttentionObservation input,
        DateTimeOffset attempt, List<AttentionEpisode> closed)
    {
        var marker = input.Marker;
        var explicitAssessment = input.Signal is "unknown" or "na";
        // Transport failure, applicability and rule-level coverage are statements about this
        // collection attempt. Its retained payload can legitimately predate the last valid sample.
        var currentAssessment = explicitAssessment && (input.Coverage is "unavailable" or "notApplicable" ||
            input.Entity is "*" or "$coverage");
        if (!currentAssessment && previous?.LastValidAt > marker) return previous;
        if (!explicitAssessment)
        {
            if (marker <= previous?.InterruptedAt) return previous;
            if (marker > attempt || input.Validity > TimeSpan.Zero && attempt - marker > input.Validity)
                input = input with { Signal = "unknown", Coverage = "stale" };
        }

        if (input.Signal is "unknown" or "na")
        {
            if (previous is { Pending: null, InterruptedAt: not null } &&
                previous.Observation.Signal == input.Signal && previous.Observation.Coverage == input.Coverage &&
                marker <= previous.Observation.Marker &&
                (input.Coverage != "unavailable" || attempt <= previous.InterruptedAt))
                return previous;
            return new(input, previous?.LastValidAt, attempt, null, previous?.Active);
        }
        if (marker <= previous?.LastValidAt) return previous;

        var active = previous?.Active;
        var bad = input.Signal == "bad" || input.Signal == "hold" && active is not null;
        if (bad == (active is not null))
        {
            if (active is not null)
                active = active with { Latest = active.Latest with { Project = input.Project, Text = input.Text,
                    Severity = input.Severity, LastObservedAt = marker, Coverage = input.Coverage } };
            return new(input, marker, null, null, active);
        }

        var pending = previous?.Pending;
        if (pending is null || input.MaxGap > TimeSpan.Zero && marker - previous!.LastValidAt > input.MaxGap)
            pending = new(marker, 1);
        else
            pending = pending with { Samples = pending.Samples + 1 };

        if (pending.Samples < Math.Max(1, input.Samples) || marker - pending.FirstAt < input.Duration)
            return new(input, marker, null, pending, active);

        if (active is null)
        {
            var issue = new AttentionIssue(input.Id, Guid.NewGuid().ToString("N"), input.Rule, input.Source,
                input.System, input.Entity, input.Project, input.Text, input.Severity, pending.FirstAt, attempt,
                marker, input.Coverage, input.SourceTime, null);
            active = new(issue, pending.Samples, issue);
        }
        else
        {
            closed.Add(active with { FirstRecoveryAt = pending.FirstAt, RecoverySamples = pending.Samples,
                RecoveredAt = attempt, Latest = active.Latest with { LastObservedAt = marker } });
            active = null;
        }
        return new(input, marker, null, null, active);
    }

    internal AttentionProjection Project(DateTimeOffset now, Func<string, bool> includesRule)
    {
        var published = _published;
        var state = published.State;
        var issues = new List<AttentionIssue>();
        var coverage = new List<AttentionCoverage>();
        bool complete = _storageHealthy;
        foreach (var entry in state.Entries.Values)
        {
            var observation = entry.Observation;
            if (!includesRule(observation.Rule)) continue;
            var status = observation.Coverage;
            if (observation.Signal is not ("unknown" or "na") && observation.Validity > TimeSpan.Zero &&
                now - observation.Marker > observation.Validity &&
                status is "fresh" or "limited") status = "stale";
            if (!_storageHealthy && status == "fresh") status = "limited";
            if (entry.Active is not null && status == "notApplicable") status = "unevaluable";
            var pending = entry.Pending is not null;
            if (pending || status is not ("fresh" or "notApplicable")) complete = false;
            var freshness = entry.LastValidAt is not { } valid ? "unknown" :
                now - valid > observation.Validity ? "stale" : "fresh";
            coverage.Add(new(observation.Rule, observation.Source, observation.Entity, status, pending, entry.LastValidAt, freshness));
            if (entry.Active is { } active)
                issues.Add(active.Latest with { Coverage = status, LastObservedAt = entry.LastValidAt!.Value,
                    FirstRecoveryAt = entry.Pending?.FirstAt, Freshness = freshness });
        }
        var sorted = issues.OrderBy(issue => issue.Severity == "error" ? 0 : issue.Severity == "warning" ? 1 : 2)
            .ThenBy(issue => issue.FirstObservedAt).ThenBy(issue => issue.Id, StringComparer.Ordinal).ToArray();
        var transitions = published.Events.Where(item => includesRule(item.Rule!)).Take(128).ToArray();
        return new(sorted, complete && coverage.Count != 0, sorted.Length, coverage, transitions);
    }

    internal IReadOnlyList<SmartThingsAttentionReading> SmartThingsReadings(DateTimeOffset now)
    {
        var state = _published.State;
        var readings = new Dictionary<string, SmartThingsAttentionReading>(StringComparer.Ordinal);
        foreach (var episode in state.Closed)
        {
            if (!AttentionRules.IsSmartThingsStreamRule(episode.Opening.Rule) || episode.RecoveredAt is not { } recovered ||
                recovered > now || recovered < now - _retention) continue;
            var id = episode.Opening.Id;
            if (!readings.TryGetValue(id, out var previous) || recovered > previous.Timestamp)
                readings[id] = new(episode.Latest, recovered);
        }
        foreach (var (id, entry) in state.Entries)
        {
            if (entry.Active is not { } active || !AttentionRules.IsSmartThingsStreamRule(entry.Observation.Rule)) continue;
            readings.Remove(id);
            var latest = active.Latest.LastObservedAt;
            var freshUntil = latest + entry.Observation.Validity;
            if (latest <= now && freshUntil > now && entry.Observation.Signal is "bad" or "hold")
                readings[id] = new(active.Latest, latest, freshUntil, entry.Observation.QuietDevice);
        }
        return readings.Values.ToArray();
    }

    private static OperationsEvent[] BuildEvents(AttentionCheckpoint state) =>
        state.Entries.Values.Where(entry => entry.Active is not null)
            .Select(entry => entry.Active!).Concat(state.Closed)
            .SelectMany(Events).OrderByDescending(item => item.DisplayTime)
            .ThenByDescending(item => item.ObservedAt).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();

    private static IEnumerable<OperationsEvent> Events(AttentionEpisode episode)
    {
        var origin = episode.Opening;
        yield return new OperationsEvent("attention:" + origin.EpisodeId + ":active", origin.Source, origin.Project,
            "attentionActivated", origin.SourceTime, origin.ConfirmedAt, origin.Severity, origin.Text, "transition",
            Rule: origin.Rule, EpisodeId: origin.EpisodeId, Entity: origin.Entity);
        if (episode.RecoveredAt is { } recovered)
            yield return new OperationsEvent("attention:" + origin.EpisodeId + ":recovered", origin.Source,
                episode.Latest.Project, "attentionRecovered", null, recovered, "info", "Återställt · " + episode.Latest.Text,
                "transition", Rule: origin.Rule, EpisodeId: origin.EpisodeId, Entity: origin.Entity);
    }
}
