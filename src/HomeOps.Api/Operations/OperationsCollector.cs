using HomeOps.Api.Operations.Telemetry.Codex;

namespace HomeOps.Api.Operations;

internal sealed class OperationsCollector(
    IEnumerable<IOperationsSource> sources,
    TimeProvider clock,
    ILogger<OperationsCollector> logger,
    OperationsActivity? activity = null,
    AttentionEngine? attention = null,
    ICodexDeveloperSummarySource? codexMonitor = null) : BackgroundService
{
    private readonly IOperationsSource[] _sources = sources.ToArray();
    private readonly Dictionary<string, StoredReading> _readings = new();
    private readonly Dictionary<string, IOperationsSource> _byKey = sources.ToDictionary(source => source.Key);
    private readonly object _publishGate = new();

    internal OperationsSnapshot Snapshot() => Snapshot(false);

    internal OperationsSnapshot OverviewSnapshot() => Snapshot(true);

    // Read just the existing envelopes, including Claude which has a separate overview endpoint.
    internal (string Key, OperationsSourceSnapshot Sample, TimeSpan StaleAfter, IReadOnlyList<OperationsEvent> Events)[]
        MobileReadings(DateTimeOffset now)
    {
        lock (_publishGate)
            return _sources.Where(s => s.Options.Enabled && s.Key is U1OperationsSource.SourceKey or
                    RoborockOperationsSource.SourceKey or "codexCapacity" or ClaudeCapacitySource.SourceKey)
                .Select(s => (s.Key, Envelope(s, now, true), TimeSpan.FromSeconds(Math.Max(1, s.Options.StaleAfterSeconds)),
                    _readings.GetValueOrDefault(s.Key)?.Reading?.Events ?? []))
                .ToArray();
    }

    internal CodexDeveloperSummary DeveloperCodexSummary(DateTimeOffset now) =>
        codexMonitor?.ReadDeveloperSummary(now) ?? CodexDeveloperSummary.Unknown;

    internal IReadOnlyList<SmartThingsAttentionReading> MobileSmartThingsReadings(DateTimeOffset now) =>
        attention?.SmartThingsReadings(now) ?? [];

    internal CodexTelemetrySummary CodexSummary()
    {
        var now = clock.GetUtcNow();
        var live = DeveloperCodexSummary(now);
        CodexCapacityData? capacity;
        CodexActivityData? activityData = null;
        lock (_publishGate)
        {
            capacity = FreshSource("codexCapacity")?.Data as CodexCapacityData;
            if (FreshSource("codexActivity") is { LastObservationAt: { } observed, Data: CodexActivityData data } &&
                CodexActivityProjection.LocalDate(observed) == CodexActivityProjection.LocalDate(now))
                activityData = data;
        }

        var weekly = capacity?.WeeklyWindow(now);
        return new(weekly?.RemainingPercent, CodexCapacityWindow.SecondsUntilReset(weekly?.ResetsAt, now),
            live.ActiveSessions, live.ActiveAgents, live.InputSessions,
            capacity?.Credits?.Balance, capacity?.ResetCreditsAvailable,
            activityData?.TodayTokens == 0 && !activityData.IsComplete && !activityData.UsesSharedHistory
                ? null : activityData?.TodayTokens,
            activityData?.TodayMainSessions == 0 && !activityData.IsComplete && !activityData.UsesSharedHistory
                ? null : activityData?.TodayMainSessions);

        OperationsSourceSnapshot? FreshSource(string key) =>
            _byKey.TryGetValue(key, out var source) && source.Options.Enabled &&
            Envelope(source, now, overview: true) is { Freshness: "fresh" } snapshot ? snapshot : null;
    }

    internal ClaudeCapacitySnapshot? ClaudeCapacitySnapshot()
    {
        lock (_publishGate)
        {
            if (_byKey.GetValueOrDefault(ClaudeCapacitySource.SourceKey) is not ClaudeCapacitySource source)
                return null;
            var now = clock.GetUtcNow();
            var envelope = Envelope(source, now, overview: true);
            if (envelope.Data is ClaudeCapacityData data)
            {
                var cutoff = now.AddDays(-source.RetentionDays);
                envelope = envelope with { Data = data with { History = data.History.Where(point => point.Timestamp >= cutoff).ToArray() } };
            }
            return new(envelope, source.Diagnostics);
        }
    }

    private OperationsSnapshot Snapshot(bool overview)
    {
        lock (_publishGate)
        {
            var now = clock.GetUtcNow();
            var entries = _sources.Where(source => source.Key != ClaudeCapacitySource.SourceKey)
                .ToDictionary(source => source.Key, source => Envelope(source, now, overview));
            var events = (overview ? activity?.LatestOverview(now) : activity?.Latest(now)) ?? [];
            var projection = overview ? attention?.Project(now, OverviewSelection.Default.IncludesRule) : null;
            if (projection is not null)
            {
                var transitions = projection.Transitions.Where(item => OverviewSelection.Default.InWindow(item, now)).ToArray();
                var selected = activity?.ForEpisodeFeed(now) ?? [];
                projection = projection with
                {
                    Complete = projection.Complete && _sources.All(source => !AttentionRules.HasOverviewRules(source.Key) || _readings.ContainsKey(source.Key)),
                    Transitions = transitions,
                    Activity = EpisodeFeed(selected, transitions)
                };
            }
            return new(now, entries, events, projection);
        }
    }

    private static OperationsEvent[] EpisodeFeed(IReadOnlyList<OperationsEvent> sourceEvents, OperationsEvent[] transitions)
    {
        var remaining = transitions.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var events = new List<OperationsEvent>(sourceEvents.Count + transitions.Length);
        foreach (var item in sourceEvents)
        {
            var match = item.Type == "weatherWarning"
                ? transitions.FirstOrDefault(transition => SameWeatherPublication(transition, item)) : null;
            if (match is not null)
                remaining.Remove(match.Id);
            events.Add(match is null ? item : item with { EpisodeId = match.EpisodeId, Entity = match.Entity, Rule = match.Rule });
        }
        return events.Concat(remaining.Values).OrderByDescending(item => item.DisplayTime)
            .ThenByDescending(item => item.ObservedAt).ThenBy(item => item.Id, StringComparer.Ordinal).Take(128).ToArray();
    }

    private static bool SameWeatherPublication(OperationsEvent transition, OperationsEvent publication) =>
        transition.Rule == "smhi" && transition.Type == "attentionActivated" &&
        publication.Source == "smhiWarnings" && publication.Type == "weatherWarning" &&
        transition.SourceTime is not null && transition.SourceTime == publication.SourceTime &&
        publication.Id == $"smhi-warning:{transition.Entity}:{publication.SourceTime.Value.UtcTicks}";

    private OperationsSourceSnapshot Envelope(IOperationsSource source, DateTimeOffset now, bool overview)
    {
        var entry = _readings.GetValueOrDefault(source.Key) ?? new StoredReading();
        var reading = entry.Reading;
        var observedAt = reading?.ObservedAt;
        var freshness = observedAt is null ? "unknown" :
            reading!.IsStale || now - observedAt > TimeSpan.FromSeconds(Math.Max(1, source.Options.StaleAfterSeconds))
                ? "stale" : "fresh";
        var status = overview && !source.Options.Enabled ? "disabled" :
            reading?.NotConfigured == true ? "notConfigured" :
            entry.Availability == "offline" ? "offline" :
            reading?.Data is null || observedAt is null ? "unknown" :
            freshness == "stale" ? "stale" : "ready";
        var data = reading?.Data;
        if (overview && data is HomeOperationsData home)
            data = home with { Measurements = home.OverviewMeasurements };
        else if (!overview && data is WakaTimeData waka)
            data = waka with { ProjectBreakdown = null, ProjectBreakdownComplete = null };

        return new(status, entry.Availability, freshness, entry.LastAttemptAt, entry.LastSuccessAt,
            observedAt, entry.LastChangeAt, data) { SuccessfulStaleRead = !entry.ReadFailed && reading?.IsStale == true };
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var source in _sources.Where(source => !source.Options.Enabled))
            Publish(source, new StoredReading(), clock.GetUtcNow());

        return Task.WhenAll(_sources.Where(source => source.Options.Enabled).Select(source => RunAsync(source, stoppingToken)));
    }

    private async Task RunAsync(IOperationsSource source, CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RefreshAsync(source, stoppingToken);
                var delay = TimeSpan.FromSeconds(Math.Clamp(source.IntervalSeconds, 1, 86_400));
                await Task.Delay(delay, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // One polling loop owns each key. A complete immutable entry replaces the previous entry.
    internal async Task RefreshAsync(IOperationsSource source, CancellationToken stoppingToken)
    {
        StoredReading previous;
        lock (_publishGate)
            previous = _readings.GetValueOrDefault(source.Key) ?? new StoredReading();
        var attemptedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(source.Options.TimeoutSeconds, 1, 120)));

        OperationsReading reading;
        try
        {
            reading = await source.ReadAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var received = clock.GetUtcNow();
            if (reading.ObservedAt > received.AddMinutes(2) || reading.SucceededAt > received.AddMinutes(2))
                throw new InvalidDataException("The source returned a future observation or retrieval time.");
        }
        catch (OperationsDeferredException)
        {
            // A local retry deadline did not contact the producer. Keep the preceding evidence and its age.
            return;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Publish(source, previous with { Availability = "offline", LastAttemptAt = attemptedAt, ReadFailed = true }, clock.GetUtcNow());
            if (previous.Availability != "offline")
                logger.LogWarning("Operations Center source {Source} is unavailable ({FailureType})",
                    source.Key, exception.GetType().Name);
            return;
        }

        var now = clock.GetUtcNow();
        if (reading.NotConfigured)
        {
            Publish(source, new StoredReading(Reading: new OperationsReading(null, null, NotConfigured: true)), now);
            return;
        }

        var lastSuccess = reading.SucceededAt ?? (reading.IsStale ? previous.LastSuccessAt : now);
        var changed = reading.ChangeKey is not null && previous.ChangeKey is not null &&
            !string.Equals(reading.ChangeKey, previous.ChangeKey, StringComparison.Ordinal);
        var next = new StoredReading(reading.IsStale ? "offline" : "online", attemptedAt, lastSuccess,
            changed ? now : previous.LastChangeAt, reading.ChangeKey ?? previous.ChangeKey, reading);
        var decisions = !reading.IsStale && reading.ObservedAt is { } timestamp &&
            now - timestamp <= TimeSpan.FromSeconds(Math.Max(1, source.Options.StaleAfterSeconds))
            ? (reading.Data as AgentControllerData)?.DecisionItems : null;
        Publish(source, next, now, reading.Events, reading.HealthSignals, decisions);
    }

    private void Publish(IOperationsSource source, StoredReading next, DateTimeOffset now,
        IReadOnlyList<OperationsEvent>? events = null, IReadOnlyDictionary<string, string>? healthSignals = null,
        IReadOnlyList<AgentControllerDecision>? decisions = null)
    {
        lock (_publishGate)
        {
            _readings[source.Key] = next;
            if (source.Key == ClaudeCapacitySource.SourceKey) return;
            activity?.Observe(source.Key, next.Availability, now, events, healthSignals, decisions, attention is not null);
            if (attention is null) return;

            var envelope = Envelope(source, now, true);
            attention.Apply(source.Key, now, AttentionRules.Evaluate(source.Key, envelope, source.Options, now));
            if (source.Key is "oddmint" or "oddmintBusiness" &&
                _byKey.TryGetValue("oddmintBusiness", out var business) && _byKey.TryGetValue("oddmint", out var hq))
            {
                var mode = AttentionRules.OddmintMode(Envelope(business, now, true), Envelope(hq, now, true),
                    business.Options, hq.Options, now);
                attention.Apply("oddmintMode", now, mode);
            }
        }
    }

    private sealed record StoredReading(
        string Availability = "unknown",
        DateTimeOffset? LastAttemptAt = null,
        DateTimeOffset? LastSuccessAt = null,
        DateTimeOffset? LastChangeAt = null,
        string? ChangeKey = null,
        OperationsReading? Reading = null,
        bool ReadFailed = false);
}
