using HomeOps.Api.Operations.Telemetry.Codex;

namespace HomeOps.Api.Operations;

internal sealed class MobileQuotas
{
    private const int ScheduleAllowanceMinutes = 5;
    private Reading? claudeReading;
    private DateTimeOffset? codexObserved;

    internal IEnumerable<MobilePost> Observe(string key, OperationsSourceSnapshot sample, DateTimeOffset now,
        TimeSpan staleAfter, IReadOnlyList<OperationsEvent>? events = null)
    {
        if (sample is not { Status: "ready", Availability: "online", Freshness: "fresh", SuccessfulStaleRead: false,
                LastObservationAt: { } observed, LastSuccessAt: { } succeeded } ||
            observed > now || succeeded > now || now - observed > staleAfter || now - succeeded > staleAfter)
            return [];

        if (key == "codexCapacity" && sample.Data is CodexCapacityData codex)
        {
            // Use the collector's actual capacityReset transition, never its persisted history.
            if (observed <= codexObserved) return [];
            var baseline = codexObserved;
            codexObserved = observed;
            if (baseline == null || observed - baseline > staleAfter || events == null || codex.Source != "appServer")
                return [];
            return events.Where(e => e is { Source: "codexCapacity", Type: "capacityReset" } &&
                    e.ObservedAt > baseline && e.ObservedAt <= now)
                .Select(e => new MobilePost("event", e.Id, "Codex", "Codex quota reset",
                    "The new quota window is active.", e.ObservedAt)).ToArray();
        }
        if (key != ClaudeCapacitySource.SourceKey || sample.Data is not ClaudeCapacityData claude ||
            observed <= claudeReading?.ObservedAt) return [];
        var previous = claudeReading;
        var active = new Dictionary<string, Window>(StringComparer.Ordinal);
        var posts = new List<MobilePost>();
        foreach (var window in ClaudeWindows(claude, observed))
        {
            var before = previous is not null && previous.Producer == claude.FreshnessEvidence
                ? previous.Windows.GetValueOrDefault(window.Id) : null;
            if (window.Reset <= observed)
            {
                // A provider can report the expired window while waiting for the next window to start.
                if (before is not null && observed - before.ObservedAt <= staleAfter &&
                    before.Minutes == window.Minutes && before.Used == window.Used &&
                    CodexQuotaTransitions.SameSchedule(before.Reset, window.Reset))
                    active.TryAdd(window.Id, before);
                continue;
            }

            if (!active.TryAdd(window.Id, window) || before is null ||
                !ConfirmedReset(before, window, staleAfter))
                continue;

            var period = window.Minutes == CodexCapacityData.WeeklyMinutes ? "weekly" : "session";
            var label = ClaudeCapacityClient.ModelScope(window.Id) is { } model ? $"Claude {model}" : "Claude";
            posts.Add(new("event", FormattableString.Invariant($"quota-reset:{key}:{window.Id}:{before.Reset.ToUnixTimeSeconds()}"),
                "Claude", $"{label} {period} quota reset", "The new quota window is active.",
                before.Reset));
        }

        claudeReading = new(claude.FreshnessEvidence, observed, active);
        return posts.ToArray();

        static bool ConfirmedReset(Window before, Window after, TimeSpan staleAfter) =>
            before.Minutes == after.Minutes && before.Reset <= after.ObservedAt &&
            after.ObservedAt - before.ObservedAt <= staleAfter && after.Used < before.Used &&
            !CodexQuotaTransitions.SameSchedule(before.Reset, after.Reset) &&
            // The new deadline should represent a full new window starting around the observed rollover.
            (after.Reset - before.Reset).TotalMinutes >= after.Minutes - ScheduleAllowanceMinutes &&
            (after.Reset - after.ObservedAt).TotalMinutes <= after.Minutes + ScheduleAllowanceMinutes;
    }

    private static IEnumerable<Window> ClaudeWindows(ClaudeCapacityData data, DateTimeOffset observed) =>
        data.Windows.Where(window => (window.Id is "five_hour" or "seven_day" || window.ModelScope != null) &&
                (window.Status is "active" or "expired") && window.WindowMinutes is > 0 &&
                window.UsedPercent is >= 0 and <= 100 && window.ResetsAt.HasValue)
            .Select(window => new Window(window.Id, window.WindowMinutes!.Value, window.UsedPercent!.Value, window.ResetsAt!.Value, observed));

    private sealed record Reading(string Producer, DateTimeOffset ObservedAt, Dictionary<string, Window> Windows);
    private sealed record Window(string Id, int Minutes, decimal Used, DateTimeOffset Reset, DateTimeOffset ObservedAt);
}
