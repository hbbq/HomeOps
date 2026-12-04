namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexQuotaPoint(DateTimeOffset Timestamp, string Source, string AccountScope, string WindowId,
    int? WindowMinutes, decimal UsedPercent, DateTimeOffset? ResetsAt, decimal? Balance, bool? Unlimited,
    int? ResetCreditsAvailable, string DurationEvidence, bool? HasCredits = null, bool? OrdinaryUsageAllowed = null);

internal sealed record CodexQuotaTransition(CodexQuotaPoint Before, CodexQuotaPoint After, string Kind,
    string? ResetType, string Evidence);

internal sealed record CodexQuotaCoverage(string Status, string[] Sources, string[] Reasons);
internal sealed record CodexQuotaHistory(CodexQuotaPoint[] Points, CodexQuotaTransition[] Transitions,
    CodexQuotaCoverage Coverage);

internal static class CodexQuotaTransitions
{
    private static readonly TimeSpan ScheduleTolerance = TimeSpan.FromSeconds(15);

    internal static bool SameSchedule(DateTimeOffset? before, DateTimeOffset? after) => before == after ||
        before is { } first && after is { } second && (second - first).Duration() <= ScheduleTolerance;

    internal static CodexQuotaTransition[] Detect(IEnumerable<CodexQuotaPoint> points)
    {
        var detected = new HashSet<CodexQuotaTransition>();
        var sourceStreams = points.GroupBy(point => (point.AccountScope, point.Source));
        foreach (var stream in sourceStreams)
        {
            foreach (var window in stream.GroupBy(point => point.WindowId))
            {
                foreach (var (before, after) in Adjacent(window))
                {
                    if (before.WindowMinutes != after.WindowMinutes)
                    {
                        if (before.WindowMinutes is not null && after.WindowMinutes is not null)
                            detected.Add(new(before, after, "periodChanged", null, "windowDurationChanged"));
                        continue;
                    }
                    if (!SameSchedule(before.ResetsAt, after.ResetsAt) && before.ResetsAt is not null && after.ResetsAt is not null)
                        detected.Add(FromSchedule(before, after));
                }
            }

            // Compare aliases only when one provider slot represents a duration at each timestamp.
            foreach (var durationStream in stream.Where(point => point.WindowMinutes is not null)
                .GroupBy(point => (Family(point.WindowId), point.WindowMinutes)))
            {
                CodexQuotaPoint? before = null;
                foreach (var observation in durationStream.GroupBy(point => point.Timestamp).OrderBy(group => group.Key))
                {
                    var after = observation.First();
                    if (observation.Any(point => point.WindowId != after.WindowId))
                    {
                        before = null;
                        continue;
                    }
                    if (before is not null && before.WindowId != after.WindowId)
                        detected.Add(new(before, after, "periodChanged", null, "windowIdentifierChanged"));
                    before = after;
                }
            }
        }

        return detected.OrderBy(change => change.After.Timestamp)
            .ThenBy(change => change.After.AccountScope, StringComparer.Ordinal)
            .ThenBy(change => change.After.Source, StringComparer.Ordinal)
            .ThenBy(change => change.After.WindowId, StringComparer.Ordinal)
            .ThenBy(change => change.Before.Timestamp)
            .ThenBy(change => change.Evidence, StringComparer.Ordinal).ToArray();
    }

    private static CodexQuotaTransition FromSchedule(CodexQuotaPoint before, CodexQuotaPoint after)
    {
        var priorReset = before.ResetsAt!.Value;
        var nextReset = after.ResetsAt!.Value;
        if (nextReset <= priorReset || after.UsedPercent >= before.UsedPercent)
            return new(before, after, "periodChanged", null, "scheduledTimeChanged");

        var interval = after.Timestamp - before.Timestamp;
        var goodBracket = interval <= (before.WindowMinutes is <= 300 ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(6));
        if (before.WindowMinutes is { } minutes)
        {
            var nextStart = nextReset.AddMinutes(-minutes);
            // A new period starts around the observed rollover, allowing for provider clock/rounding.
            var fullNewWindow = nextStart >= before.Timestamp.AddMinutes(-5) && nextStart <= after.Timestamp.AddMinutes(5);
            if (goodBracket && fullNewWindow && priorReset > before.Timestamp && priorReset <= after.Timestamp)
                return new(before, after, "reset", "ordinary", "scheduledRollover");
            if (fullNewWindow && interval <= TimeSpan.FromMinutes(15) && after.Timestamp < priorReset.AddMinutes(-15) &&
                before.AccountScope.StartsWith("account-", StringComparison.Ordinal) &&
                before.ResetCreditsAvailable is { } bank && after.ResetCreditsAvailable == bank - 1 &&
                before.UsedPercent - after.UsedPercent >= 3)
                return new(before, after, "reset", "manual", "earlyRolloverAndBankDecrease");
        }
        // Timing by itself cannot establish a global reset, even when several windows shift together.
        return new(before, after, "reset", "unknown", "lowerUsageAndNewSchedule");
    }

    private static string Family(string window)
    {
        var slash = window.LastIndexOf('/');
        return slash > 0 ? window[..slash] : window;
    }

    private static IEnumerable<(CodexQuotaPoint Before, CodexQuotaPoint After)> Adjacent(IEnumerable<CodexQuotaPoint> points)
    {
        CodexQuotaPoint? before = null;
        foreach (var after in points.OrderBy(point => point.Timestamp))
        {
            if (before is not null && after.Timestamp > before.Timestamp)
                yield return (before, after);
            before = after;
        }
    }
}
