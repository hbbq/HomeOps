namespace HomeOps.Api.History.Baselines;

internal static class DigitalBaselines
{
    private const int Horizon = 84;

    private static readonly Metric[] CodexMetrics =
    [
        new("codex.tokens", "tokens", usage => usage.Amount),
        new("codex.sessions", "sessions", usage => usage.Sessions)
    ];

    private static readonly Metric[] GitMetrics = [new("git.commits", "commits", usage => usage.Amount)];
    private static readonly Metric[] WakaTimeMetrics = [new("wakatime.seconds", "seconds", usage => usage.Amount / 1000d)];

    internal static Input[] Calculate(UsageSnapshot data, DateTimeOffset asOf) => Calculate(data, asOf, CodexMetrics);

    internal static Input[] Git(UsageSnapshot data, DateTimeOffset asOf) => Calculate(data, asOf, GitMetrics);

    internal static Input[] WakaTime(UsageSnapshot data, DateTimeOffset asOf) => Calculate(data, asOf, WakaTimeMetrics);

    private static Input[] Calculate(UsageSnapshot data, DateTimeOffset asOf, Metric[] metrics)
    {
        var end = data.Watermark is { } watermark
            ? (watermark < asOf ? watermark : asOf).ToUniversalTime()
            : (DateTimeOffset?)null;

        return
        [
            .. CalculateWindow(data, end, "1h", TimeSpan.FromHours(1), metrics),
            .. CalculateWindow(data, end, "4h", TimeSpan.FromHours(4), metrics),
            .. CalculateWindow(data, end, "today", null, metrics)
        ];
    }

    private static Input[] CalculateWindow(UsageSnapshot data, DateTimeOffset? end, string window, TimeSpan? rolling,
        Metric[] metrics)
    {
        var start = end is { } targetEnd
            ? rolling is { } duration ? targetEnd - duration : Midnight(targetEnd)
            : (DateTimeOffset?)null;

        if (start is null || end is null)
            return Missing("missing", "noWatermark");
        if (start == end)
            return Missing("missing", "noElapsedDay");

        var target = data.Read(start.Value, end.Value);
        if (target.Exclusion is { } exclusion)
            return Missing(exclusion switch
            {
                "stale" => "stale",
                "prehistory" => "missing",
                _ => "partial"
            }, exclusion);

        var durationElapsed = end.Value - start.Value;
        var history = Enumerable.Range(1, Horizon)
            .Select(age => ReadHistory(data, start.Value, end.Value, durationElapsed, rolling is null, age))
            .ToArray();
        var previous = rolling is not null
            ? data.Read(start.Value - durationElapsed, start.Value)
            : history[0].Value;

        return metrics.Select(MakeInput).ToArray();

        Input MakeInput(Metric metric)
        {
            var read = metric.Read;
            var observed = read(target);
            var selected = SelectReference(Blocks(history, read), data.Reasons);
            return new Input(metric.Name, metric.Unit, window, start, end, observed,
                selected.Eligible ? "available" : "insufficientHistory", selected.Reference,
                previous.Exclusion is null
                    ? new Change(rolling is null ? "previousDay" : "previousWindow", observed - read(previous))
                    : null,
                selected.Eligible ? Shift(selected.Reference) : null,
                data.Watermark, selected.Alternatives, data.Revision);
        }

        Input[] Missing(string status, string reason)
        {
            var reference = new Reference("daily12w", [], Horizon, "none", data.Reasons.Append(reason).Distinct().ToArray());
            return metrics.Select(metric => new Input(metric.Name, metric.Unit, window, start, end, null,
                status, reference, Watermark: data.Watermark, Revision: data.Revision)).ToArray();
        }
    }

    // Daily candidates cover the full horizon in descending date order.
    private static Selection SelectReference(Block[] daily, string[] sourceReasons)
    {
        var weekly = daily.Where((_, index) => (index + 1) % 7 == 0).ToArray();
        var weeklyEligible = Eligible(weekly, 6, 5);
        var candidates = weeklyEligible ? weekly : daily;
        var alternative = weeklyEligible ? daily : weekly;
        var eligible = weeklyEligible || Eligible(daily, 14, 10);
        var reasons = new List<string>(sourceReasons);
        if (!weeklyEligible)
            reasons.Add("weeklySupportInsufficient");
        if (!eligible)
            reasons.Add("dailySupportInsufficient");
        var moderate = weeklyEligible && sourceReasons.Length == 0 &&
            weekly.Count(IsComplete) >= 8 && Coverage(weekly) >= 0.9;
        var confidence = eligible ? moderate ? "moderate" : "limited" : "none";
        var reference = new Reference(weeklyEligible ? "weekly12w" : "daily12w", candidates,
            candidates.Length, confidence, reasons.Distinct().ToArray());
        return new Selection(reference, alternative, eligible);
    }

    private static Candidate ReadHistory(UsageSnapshot data, DateTimeOffset targetStart, DateTimeOffset targetEnd,
        TimeSpan duration, bool today, int age)
    {
        var matchedEnd = Stockholm.Match(targetEnd, age);
        // Retain the requested wall time and original offset when there is no UTC match.
        var end = matchedEnd?.ToUniversalTime() ?? TimeZoneInfo.ConvertTime(targetEnd, Stockholm.Zone).AddDays(-age);
        var start = today ? Midnight(end) : end - duration;
        string? exclusion;
        if (data.Earliest is not { } earliest || start < earliest)
        {
            exclusion = "prehistory";
        }
        else if (matchedEnd is null)
        {
            exclusion = "clockPositionUnavailable";
        }
        else if (today && start + duration != end)
        {
            exclusion = "elapsedDayMismatch";
        }
        else if (end > targetStart)
        {
            exclusion = "overlapsTarget";
        }
        else
        {
            exclusion = null;
        }

        return new Candidate(start, end, age, exclusion is null
            ? data.Read(start, end)
            : new UsageWindow(0, 0, exclusion));
    }

    private static DateTimeOffset Midnight(DateTimeOffset instant)
    {
        var localDate = TimeZoneInfo.ConvertTime(instant, Stockholm.Zone).Date;
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localDate, Stockholm.Zone));
    }

    private static bool IsComplete(Block block) => block.Exclusion is null && block.Value is not null;

    private static bool Eligible(Block[] candidates, int minimumCount, double minimumEffective)
    {
        var complete = candidates.Where(IsComplete).ToArray();
        return complete.Length >= minimumCount && Coverage(candidates) >= 0.75 &&
            Stats.Effective(complete.Select(candidate => candidate.Weight)) >= minimumEffective;
    }

    private static double Coverage(Block[] candidates)
    {
        var inHistory = candidates.Count(candidate => candidate.Exclusion != "prehistory");
        return inHistory == 0
            ? 0
            : (double)candidates.Count(IsComplete) / inHistory;
    }

    private static Block[] Blocks(Candidate[] candidates, Func<UsageWindow, double> read) =>
        candidates.Select(candidate =>
        {
            var exclusion = candidate.Value.Exclusion;
            return new Block(candidate.Start, candidate.End, exclusion is null ? read(candidate.Value) : null,
                candidate.Weight, exclusion is null ? 1 : 0, 1, exclusion);
        }).ToArray();

    private static Change? Shift(Reference reference)
    {
        var weekly = reference.Type == "weekly12w";
        var recentCount = weekly ? 4 : 3;
        var required = weekly ? 12 : 7;
        var cohort = reference.Blocks.Take(required).ToArray();
        if (cohort.Length != required || !cohort.All(IsComplete))
            return null;

        var recent = Stats.Median(cohort.Take(recentCount).Select(candidate => candidate.Value!.Value));
        var older = Stats.Median(cohort.Skip(recentCount).Select(candidate => candidate.Value!.Value));
        return new Change(weekly ? "recent4wVsPrior8w" : "recent3dVsPrior4d", recent - older);
    }

    private sealed record Selection(Reference Reference, Block[] Alternatives, bool Eligible);

    private sealed record Metric(string Name, string Unit, Func<UsageWindow, double> Read);

    private sealed record Candidate(DateTimeOffset Start, DateTimeOffset End, int Age, UsageWindow Value)
    {
        internal double Weight => Math.Pow(2, -Age / 28d);
    }
}
