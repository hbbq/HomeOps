using System.Text.Json.Serialization;

namespace HomeOps.Api.Operations;

internal sealed record AgentHistoryActive(string Stage, string? Project, DateTimeOffset StartedAt,
    [property: JsonIgnore] Guid RunId);
internal sealed record AgentHistoryRecent(string Stage, string? Project, string Outcome, DateTimeOffset CompletedAt);
internal sealed record AgentHistoryTotals(int? Runs, int? Steps, int? Implementations, int? Failures);
internal sealed record AgentHistoryProject(string Name, int Steps, int Implementations, int Failures);
internal sealed record AgentHistoryRecurring(string Stage, string? Project, int Count, string Problem);
internal sealed record AgentRecurrenceEvidence(string Repository, string Stage, bool Repeated, string LatestOutcome,
    DateTimeOffset CompletedAt);
internal sealed record AgentHistoryData(
    IReadOnlyList<AgentHistoryActive> Active,
    IReadOnlyList<AgentHistoryRecent> Recent,
    AgentHistoryTotals Today,
    AgentHistoryTotals LastSevenDays,
    IReadOnlyList<AgentHistoryProject> Projects,
    IReadOnlyList<AgentHistoryRecurring> Recurring,
    int UnresolvedCount,
    DateTimeOffset? CoverageSince,
    bool HasCompleteToday,
    bool HasCompleteSevenDays)
{
    [JsonIgnore]
    internal IReadOnlyList<AgentRecurrenceEvidence> RecurrenceEvidence { get; init; } = [];

    [JsonIgnore]
    internal DateTimeOffset? ScannedAt { get; init; }
    public bool IdleConfirmed { get; init; }
    public DateTimeOffset? WorkObservedAt { get; init; }
}

internal sealed record AgentHistoryProjection(AgentHistoryData Data, IReadOnlyList<OperationsEvent> Events)
{
    private static readonly TimeZoneInfo Stockholm = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    internal static AgentHistoryProjection Build(AgentHistoryCheckpoint state, IReadOnlyList<AgentHistoryActive> active,
        DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Stockholm).DateTime);
        var week = today.AddDays(-6);
        var todayStart = StartOfDay(today);
        var weekStart = StartOfDay(week);
        var coverageSince = state.CoverageSince;
        var completeToday = coverageSince <= todayStart;
        var completeWeek = coverageSince <= weekStart;

        var runs = state.Runs.Values;
        var completedRuns = runs.Where(run => run.Summary is { Result: "success" or "error" } summary && summary.At <= now).ToArray();
        var outcomes = runs.SelectMany(Outcomes).Where(outcome => outcome.At <= now).ToArray();
        var successfulImplementations = outcomes.Where(outcome => outcome.Outcome == "implementation_delivered")
            .GroupBy(outcome => outcome.Subject, StringComparer.OrdinalIgnoreCase)
            .Select(implementation => implementation.OrderBy(outcome => outcome.At).First()).ToArray();
        var steps = outcomes.Where(outcome => outcome.Outcome is "success" or "proposed_idea" or "implementation_delivered").ToArray();
        var failures = outcomes.Where(outcome => outcome.Outcome is "error" or "verification_failed").ToArray();
        var metricsToday = Totals(todayStart);
        var metricsWeek = Totals(weekStart);
        var byProject = outcomes.Where(outcome => outcome.At >= weekStart && outcome.Project is not null)
            .GroupBy(outcome => outcome.Project!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new AgentHistoryProject(group.Key,
                group.Count(outcome => outcome.Outcome is "success" or "proposed_idea" or "implementation_delivered"),
                successfulImplementations.Count(outcome => outcome.At >= weekStart &&
                    string.Equals(outcome.Project, group.Key, StringComparison.OrdinalIgnoreCase)),
                group.Count(outcome => outcome.Outcome is "error" or "verification_failed")))
            .OrderByDescending(project => project.Steps + project.Failures).ThenBy(project => project.Name).ToArray();
        var recurring = failures.Where(outcome => outcome.At >= weekStart)
            .GroupBy(outcome => (outcome.Stage, outcome.Project, outcome.Outcome))
            .Where(group => group.Count() > 1)
            .Select(group => new AgentHistoryRecurring(group.Key.Stage, group.Key.Project, group.Count(), group.Key.Outcome))
            .OrderByDescending(problem => problem.Count).ThenBy(problem => problem.Stage).Take(8).ToArray();
        var recent = outcomes.OrderByDescending(outcome => outcome.At).Take(12)
            .Select(outcome => new AgentHistoryRecent(outcome.Stage, outcome.Project,
                outcome.Outcome == "implementation_delivered" ? "success" : outcome.Outcome, outcome.At))
            .ToArray();
        var data = new AgentHistoryData(active, recent, metricsToday, metricsWeek, byProject, recurring,
            runs.Count(run => run.StartedAt is not null && run.Summary is null),
            coverageSince, completeToday, completeWeek)
        {
            // Keep the bounded display rows independent of the evidence used to decide recovery.
            RecurrenceEvidence = outcomes.Where(o => o.Repository != null && o.At >= weekStart)
                .GroupBy(o => (Repository: o.Repository!.ToLowerInvariant(), o.Stage))
                .Select(group =>
                {
                    var latest = group.MaxBy(o => o.At)!;
                    var repeated = group.Where(o => o.Outcome is "error" or "verification_failed")
                        .GroupBy(o => o.Outcome).Any(failure => failure.Count() >= 2);
                    return new AgentRecurrenceEvidence(group.Key.Repository, group.Key.Stage, repeated,
                        latest.Outcome, latest.At);
                }).ToArray()
        };

        // Distinct per subject for delivered implementations. Suppress repeated errors from one
        // stage/project/problem within 15 minutes while preserving their individual run counts.
        var dedupedFailures = failures.GroupBy(outcome => (outcome.Stage, outcome.Project, outcome.Outcome))
            .SelectMany(group => DebouncedFailures(group.OrderBy(outcome => outcome.At)));
        var live = active.ToDictionary(item => item.RunId);
        var starts = runs.Where(run => run.Stage is "investigate" or "implement" &&
            run.StartedAt is not null &&
            (live.ContainsKey(run.Id) || run.Summary is { Result: "success", Items.Length: > 0 }));
        var events = steps.Where(outcome => outcome.Outcome != "implementation_delivered")
            .Concat(successfulImplementations).Concat(dedupedFailures).Select(ToEvent)
            .Concat(starts.Select(run => StartEvent(run, live.GetValueOrDefault(run.Id)?.Project)))
            .OrderByDescending(item => item.SourceTime).Take(2500).ToArray();
        return new(data, events);

        AgentHistoryTotals Totals(DateTimeOffset since) => coverageSince is null
            ? new(null, null, null, null)
            : new(completedRuns.Count(run => run.Summary!.At >= since),
                steps.Count(outcome => outcome.At >= since),
                successfulImplementations.Count(outcome => outcome.At >= since),
                failures.Count(outcome => outcome.At >= since));
    }

    internal static IReadOnlyList<AgentHistoryRun> MatchActive(IEnumerable<AgentHistoryRun> runs,
        IReadOnlyList<DateTimeOffset> startedProcesses, DateTimeOffset now)
    {
        var unresolved = runs.Where(run => run.Summary is null && run.StartedAt is { } started &&
            started <= now && now - started <= TimeSpan.FromSeconds(
                Math.Clamp(run.TimeoutSeconds ?? 1800, 60, 8 * 60 * 60) + 900)).ToArray();
        var result = new List<AgentHistoryRun>();
        foreach (var process in startedProcesses)
        {
            // The managed runner starts one fresh child per workflow invocation. A late or
            // ambiguous match can be a reused PID, another command, or an orphaned historical row.
            var matches = unresolved.Where(run => run.StartedAt!.Value >= process.AddSeconds(-2)
                && run.StartedAt.Value <= process.AddSeconds(30)).ToArray();
            if (matches.Length == 1 && result.All(run => run.Id != matches[0].Id))
            {
                result.Add(matches[0]);
            }
        }
        return result;
    }

    private static DateTimeOffset StartOfDay(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), Stockholm);

    private static IEnumerable<AgentHistoryOutcome> Outcomes(AgentHistoryRun run)
    {
        foreach (var result in run.RepositoryResults ?? [])
        {
            if (result.Outcome == "proposed_idea")
            {
                yield return new AgentHistoryOutcome($"{run.Id:N}:{result.Repository}", result.Repository,
                    "ideate", result.Outcome, result.At, result.ObservedAt);
            }
        }

        var summary = run.Summary;
        if (summary is null) yield break;
        if (summary.Result == "error")
        {
            var repository = summary.VerificationFailed ? summary.Items.LastOrDefault()?.Repository :
                summary.Repositories.Length == 1 ? summary.Repositories[0] : null;
            yield return new AgentHistoryOutcome($"{run.Id:N}:error", repository, run.Stage,
                summary.VerificationFailed ? "verification_failed" : "error", summary.At, summary.ObservedAt);
        }
        if (summary.Result != "success" || run.Stage == "ideate" ||
            (run.Stage == "review" && summary.Items.Length != 1))
        {
            yield break;
        }

        var kind = run.Stage == "review" ? "pull request" : "issue";
        foreach (var item in summary.Items.Where(item => item.Kind == kind))
        {
            var subject = $"{item.Repository}:{item.Kind}:{item.Number}";
            var outcome = run.Stage == "implement" ? "implementation_delivered" : "success";
            var id = run.Stage == "implement" ? subject : $"{run.Id:N}:{subject}";
            yield return new AgentHistoryOutcome(id, item.Repository, run.Stage, outcome, summary.At, summary.ObservedAt);
        }
    }

    private static IEnumerable<AgentHistoryOutcome> DebouncedFailures(IEnumerable<AgentHistoryOutcome> failures)
    {
        DateTimeOffset? previous = null;
        foreach (var failure in failures)
        {
            if (previous is null || failure.At - previous >= TimeSpan.FromMinutes(15))
            {
                yield return failure;
                previous = failure.At;
            }
        }
    }

    private static OperationsEvent ToEvent(AgentHistoryOutcome outcome)
    {
        var isFailure = outcome.Outcome is "error" or "verification_failed";
        var text = outcome.Outcome switch
        {
            "implementation_delivered" => "Implementation levererad till PR",
            "verification_failed" => "Verifiering misslyckades",
            "proposed_idea" => "Ny idé registrerades",
            "error" => outcome.Stage switch
            {
                "ideate" => "Idégenerering misslyckades",
                "triage" => "Triage misslyckades",
                "investigate" => "Utredning misslyckades",
                "implement" => "Implementation misslyckades",
                "review" => "Granskning misslyckades",
                _ => "Körning misslyckades"
            },
            _ => outcome.Stage switch
            {
                "triage" => "Triage slutfördes",
                "investigate" => "Utredning slutfördes",
                "review" => "Granskning slutfördes",
                _ => "Arbetssteg slutfördes"
            }
        };
        return new OperationsEvent($"agent:{outcome.Stage}:{outcome.Subject}", "agentController", outcome.Project,
            outcome.Outcome == "success" ? $"{outcome.Stage}_completed" : outcome.Outcome,
            outcome.At, outcome.ObservedAt, isFailure ? "warning" : "info", text, "event");
    }

    private static OperationsEvent StartEvent(AgentHistoryRun run, string? liveProject)
    {
        var repositories = (run.Summary?.Items ?? []).Select(item => item.Repository)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return new OperationsEvent($"agent:{run.Id:N}:started", "agentController",
            liveProject ?? (repositories.Length == 1 ? AgentHistoryLog.Project(repositories[0]) : null),
            $"{run.Stage}_started", run.StartedAt, run.StartObservedAt!.Value, "info",
            run.Stage == "investigate" ? "Utredningskörning startade" : "Implementationskörning startade", "event");
    }

    private sealed record AgentHistoryOutcome(string Subject, string? Repository, string Stage,
        string Outcome, DateTimeOffset At, DateTimeOffset ObservedAt)
    {
        public string? Project => Repository is null ? null : AgentHistoryLog.Project(Repository);
    }
}
