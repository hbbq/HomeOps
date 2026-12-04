namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexQuotaChartPoint(DateTimeOffset At, decimal UsedPercent, string Source,
    DateTimeOffset? ResetsAt, bool GapBefore);
internal sealed record CodexQuotaChartTransition(DateTimeOffset From, DateTimeOffset To, string Kind, string? ResetType,
    string Evidence, decimal BeforePercent, decimal AfterPercent);
internal sealed record CodexQuotaObservedPeriod(DateTimeOffset From, DateTimeOffset To, DateTimeOffset? ResetsAt,
    decimal ObservedHours, decimal StartPercent, decimal EndPercent, decimal ChangePercent, bool Complete);
internal sealed record CodexQuotaScenario(string Name, decimal PointsPerHour, decimal PointsPerDay,
    decimal? HoursUntilExhaustion, bool? ResetBeforeExhaustion, decimal? AdditionalHoursIfFullBanked);
internal sealed record CodexQuotaForecast(string Status, string? Reason, DateTimeOffset? AsOf,
    DateTimeOffset? ResetsAt, decimal? UsedPercent, int? AvailableBankedResets, IReadOnlyList<CodexQuotaScenario> Scenarios,
    int RateSamples = 0);
internal sealed record CodexQuotaPeriodMatch(DateTimeOffset ResetsAt, int Intervals, decimal? MedianPointsPer100Credits);
internal sealed record CodexQuotaMatchSample(DateTimeOffset From, DateTimeOffset To, decimal EstimatedCredits,
    decimal ChangePercent, bool AssumedSpeed);
internal sealed record CodexQuotaMatching(int CandidateIntervals, int SampledIntervals, int MatchedIntervals, int AssumedSpeedIntervals,
    decimal? MedianPointsPer100Credits, decimal? LowPointsPer100Credits, decimal? HighPointsPer100Credits,
    IReadOnlyList<CodexQuotaPeriodMatch> Periods, IReadOnlyList<CodexQuotaMatchSample> Samples);
internal sealed record CodexQuotaWindowAnalysis(string Id, string Label, int? DurationMinutes, string AccountScope,
    IReadOnlyList<CodexQuotaChartPoint> Points, IReadOnlyList<CodexQuotaChartTransition> Transitions,
    IReadOnlyList<CodexQuotaObservedPeriod> Periods, CodexQuotaForecast Forecast, CodexQuotaMatching Matching);
internal sealed record CodexQuotaEntitlement(DateTimeOffset At, string Source, string AccountScope,
    int? ResetCreditsAvailable, decimal? Balance, bool? Unlimited);

internal static class CodexQuotaAnalysis
{
    private const int ChartLimit = 720;
    private const int MatchLimit = 120;

    internal static IReadOnlyList<CodexQuotaWindowAnalysis> Analyze(CodexQuotaHistory history, CodexAnalyticsRange range,
        DateTimeOffset now, CodexAnalyticsStore usage)
    {
        using var connection = usage.OpenRead();
        using var transaction = connection.BeginTransaction(deferred: true);

        // A provider can move the same duration from secondary to primary. Keep simultaneous
        // same-duration slots separate when there is evidence that they represent distinct limits.
        var parallel = history.Points.Where(point => point.WindowMinutes is not null)
            .GroupBy(point => (point.AccountScope, Bucket: BucketOf(point), point.WindowMinutes, point.Timestamp))
            .Where(siblings => siblings.Select(point => point.WindowId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(siblings => (siblings.Key.AccountScope, siblings.Key.Bucket, siblings.Key.WindowMinutes)).ToHashSet();
        (string AccountScope, string WindowId, int? WindowMinutes) GroupOf(CodexQuotaPoint point)
        {
            var bucket = BucketOf(point);
            var id = point.WindowMinutes is null || parallel.Contains((point.AccountScope, bucket, point.WindowMinutes))
                ? point.WindowId : bucket;
            return (point.AccountScope, id, point.WindowMinutes);
        }

        return history.Points.GroupBy(GroupOf)
            .OrderBy(group => group.Key.WindowMinutes == 10080 ? 0 : group.Key.WindowMinutes == 300 ? 1 : 2)
            .ThenBy(group => group.Key.WindowId, StringComparer.Ordinal).ThenBy(group => group.Key.AccountScope, StringComparer.Ordinal)
            .Take(16).Select(group =>
            {
                var ordered = group.OrderBy(point => point.Timestamp).ThenBy(point => SourceOrder(point.Source))
                    .DistinctBy(point => point.Timestamp).ToArray();
                var points = Within(ordered, range);
                var transitions = history.Transitions.Where(change => (InGroup(change.After) || InGroup(change.Before)) &&
                    change.After.Timestamp >= range.From && change.After.Timestamp < range.To)
                    .OrderBy(change => change.After.Timestamp).TakeLast(240).ToArray();
                var slices = Intervals(points, transitions).ToArray();
                var matching = Match(slices, now, usage, connection, transaction);
                return new CodexQuotaWindowAnalysis($"{group.Key.AccountScope}/{group.Key.WindowId}/{group.Key.WindowMinutes}",
                    WindowLabel(group.Key.WindowMinutes),
                    group.Key.WindowMinutes, group.Key.AccountScope, Chart(points, transitions),
                    transitions.Select(change => new CodexQuotaChartTransition(change.Before.Timestamp, change.After.Timestamp,
                        change.Kind, change.ResetType, change.Evidence, change.Before.UsedPercent, change.After.UsedPercent)).ToArray(),
                    Periods(points, transitions), Forecast(ordered, transitions, range, now), matching);

                bool InGroup(CodexQuotaPoint point) => GroupOf(point) == group.Key;
            }).Where(window => window.Points.Count > 0 || window.Transitions.Count > 0).ToArray();
    }

    internal static IReadOnlyList<CodexQuotaEntitlement> Entitlements(CodexQuotaHistory history, CodexAnalyticsRange range)
    {
        const int limit = 300;
        var changes = new List<CodexQuotaEntitlement>();
        foreach (var stream in Within(history.Points, range).GroupBy(point => (point.AccountScope, point.Source)))
        {
            if (!stream.Any(point => point.Balance is not null || point.ResetCreditsAvailable is not null || point.Unlimited is not null))
                continue;
            var points = stream.OrderBy(point => point.Timestamp).DistinctBy(point => point.Timestamp).ToArray();
            for (var index = 0; index < points.Length; index++)
            {
                var point = points[index];
                if (index != 0 && index != points.Length - 1 && Balance(point) == Balance(points[index - 1])) continue;
                changes.Add(new(point.Timestamp, point.Source, point.AccountScope,
                    point.ResetCreditsAvailable, point.Balance, point.Unlimited));
            }
        }
        var ordered = changes.OrderByDescending(row => row.At).ThenBy(row => row.AccountScope, StringComparer.Ordinal)
            .ThenBy(row => SourceOrder(row.Source)).ToArray();
        return ordered.Length <= limit ? ordered : Enumerable.Range(0, limit)
            .Select(index => ordered[index * (ordered.Length - 1) / (limit - 1)]).ToArray();

        static (int?, decimal?, bool?) Balance(CodexQuotaPoint point) =>
            (point.ResetCreditsAvailable, point.Balance, point.Unlimited);
    }

    private static CodexQuotaPoint[] Within(IEnumerable<CodexQuotaPoint> points, CodexAnalyticsRange range) =>
        points.Where(point => point.Timestamp >= range.From && point.Timestamp < range.To).ToArray();

    private static string WindowLabel(int? minutes) => minutes switch
    {
        10080 => "Veckokvot",
        300 => "Femtimmarskvot",
        null => "Okänd fönsterlängd",
        _ => $"{minutes} minuter"
    };

    private static string BucketOf(CodexQuotaPoint point)
    {
        var separator = point.WindowId.LastIndexOf('/');
        return separator > 0 ? point.WindowId[..separator] : point.WindowId;
    }

    private static int SourceOrder(string source) => source == "appServer" ? 0 : 1;

    private static TimeSpan MaximumGap(int? minutes) =>
        TimeSpan.FromMinutes(minutes switch { 300 => 45, 10080 => 120, _ => 45 });

    private static CodexQuotaChartPoint[] Chart(CodexQuotaPoint[] points, CodexQuotaTransition[] transitions)
    {
        // Keep both sides of significant changes, then thin uniformly. Carry breaks across omitted points.
        if (points.Length == 0) return [];
        var jumpTimes = transitions.SelectMany(change => new[] { change.Before.Timestamp, change.After.Timestamp }).ToHashSet();
        var thinned = new List<CodexQuotaChartPoint>(Math.Min(points.Length, ChartLimit));
        var divisor = Math.Max(1, (int)Math.Ceiling((double)points.Length / ChartLimit));
        var broken = false;
        for (var index = 0; index < points.Length; index++)
        {
            var point = points[index];
            if (index > 0)
                broken |= HasBreak(points[index - 1], point);
            if (index % divisor != 0 && index != points.Length - 1 && !jumpTimes.Contains(point.Timestamp))
                continue;
            thinned.Add(new(point.Timestamp, point.UsedPercent, point.Source, point.ResetsAt, broken));
            broken = false;
        }
        return thinned.ToArray();
    }

    private static bool HasBreak(CodexQuotaPoint previous, CodexQuotaPoint after) =>
        previous.Source != after.Source || after.Timestamp - previous.Timestamp > MaximumGap(after.WindowMinutes) ||
        !CodexQuotaTransitions.SameSchedule(previous.ResetsAt, after.ResetsAt) || after.UsedPercent < previous.UsedPercent;

    private static CodexQuotaObservedPeriod[] Periods(CodexQuotaPoint[] points, CodexQuotaTransition[] transitions)
    {
        if (points.Length == 0) return [];
        var boundaries = transitions.Where(change => change.Kind is "reset" or "periodChanged")
            .Select(change => change.After.Timestamp).ToHashSet();
        var periods = new List<CodexQuotaObservedPeriod>();
        var begin = 0;
        var hasGap = false;
        for (var index = 1; index <= points.Length; index++)
        {
            if (index < points.Length && !boundaries.Contains(points[index].Timestamp) &&
                CodexQuotaTransitions.SameSchedule(points[index].ResetsAt, points[index - 1].ResetsAt) &&
                (points[index].ResetsAt is not null || !HasBreak(points[index - 1], points[index])))
            {
                hasGap |= HasBreak(points[index - 1], points[index]);
                continue;
            }
            var first = points[begin];
            var last = points[index - 1];
            var complete = !hasGap && first.WindowMinutes is > 0 and <= 525600 && first.ResetsAt is { } reset &&
                first.Timestamp >= reset.AddMinutes(-first.WindowMinutes.Value) &&
                first.Timestamp - reset.AddMinutes(-first.WindowMinutes.Value) <= MaximumGap(first.WindowMinutes) &&
                reset >= last.Timestamp && reset - last.Timestamp <= MaximumGap(last.WindowMinutes) &&
                first.Timestamp < last.Timestamp;
            periods.Add(new(first.Timestamp, last.Timestamp, last.ResetsAt, Hours(last.Timestamp - first.Timestamp),
                first.UsedPercent, last.UsedPercent, last.UsedPercent - first.UsedPercent, complete));
            begin = index;
            hasGap = false;
        }
        return periods.TakeLast(120).ToArray();
    }

    private static IEnumerable<Interval> Intervals(CodexQuotaPoint[] points, IReadOnlyList<CodexQuotaTransition> transitions)
    {
        var excluded = transitions.Select(change => change.After.Timestamp).ToHashSet();
        DateTimeOffset? periodKey = points.FirstOrDefault()?.ResetsAt;
        for (var index = 1; index < points.Length; index++)
        {
            var before = points[index - 1];
            var after = points[index];
            if (index > 1 && (!CodexQuotaTransitions.SameSchedule(points[index - 2].ResetsAt, before.ResetsAt) ||
                              excluded.Contains(before.Timestamp)))
                periodKey = before.ResetsAt;
            if (before.Source != "appServer" || after.WindowMinutes is not (300 or 10080) ||
                before.ResetsAt is not { } reset || before.Timestamp >= reset || after.Timestamp >= reset ||
                after.Timestamp - before.Timestamp < TimeSpan.FromMinutes(2) || HasBreak(before, after) ||
                excluded.Contains(after.Timestamp))
                continue;
            yield return new(before, after, after.UsedPercent - before.UsedPercent, periodKey ?? reset);
        }
    }

    private static CodexQuotaMatching Match(Interval[] slices, DateTimeOffset now, CodexAnalyticsStore usage,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        // Historical comparisons sample bounded non-overlapping pairs spanning the entire selection.
        var candidates = slices.Where(slice => slice.From.UsedPercent < 100 && slice.To.UsedPercent < 100).ToArray();
        // A short quota interval cannot be matched to a fraction of a compacted UTC day.
        var detailedAfter = new DateTimeOffset(now.UtcDateTime.Date.AddDays(-90), TimeSpan.Zero);
        var detailed = candidates.Where(slice => slice.From.Timestamp >= detailedAfter).ToArray();
        if (detailed.Length == 0) return new(candidates.Length, 0, 0, 0, null, null, null, [], []);
        var chosen = detailed.Length <= MatchLimit ? detailed : Enumerable.Range(0, MatchLimit)
            .Select(index => detailed[index * (detailed.Length - 1) / (MatchLimit - 1)]).ToArray();
        var ranges = chosen.Select(interval => new CodexAnalyticsRange(interval.From.Timestamp, interval.To.Timestamp)).ToArray();
        var rates = CodexAnalyticsQueries.ReadCreditIntervals(connection, ranges, transaction);
        var matches = new List<(DateTimeOffset Reset, decimal Rate, bool Assumed)>();
        var samples = new List<CodexQuotaMatchSample>();
        for (var index = 0; index < rates.Count; index++)
        {
            var totals = rates[index];
            if (totals.EstimatedCredits is not > 0 || totals.RatedResponses != totals.Responses)
                continue;
            var range = ranges[index];
            if (usage.GetCoverage(connection, range.From, range.To, transaction).Status != "complete")
                continue;
            var interval = chosen[index];
            var assumed = totals.AssumedSpeedResponses > 0;
            matches.Add((interval.Period, interval.Delta / totals.EstimatedCredits.Value * 100, assumed));
            samples.Add(new(range.From, range.To, totals.EstimatedCredits.Value, interval.Delta, assumed));
        }

        var ratios = matches.Select(match => match.Rate).Order().ToArray();
        return new(candidates.Length, chosen.Length, matches.Count, matches.Count(match => match.Assumed),
            Enough(ratios, .5m), Enough(ratios, .25m), Enough(ratios, .75m),
            matches.GroupBy(match => match.Reset).OrderByDescending(group => group.Key).Take(24)
                .Select(group => new CodexQuotaPeriodMatch(group.Key, group.Count(),
                    Enough(group.Select(match => match.Rate).Order().ToArray(), .5m))).ToArray(),
            samples.TakeLast(24).Reverse().ToArray());
    }

    internal static CodexQuotaForecast Forecast(CodexQuotaPoint[] ordered, IReadOnlyList<CodexQuotaTransition> transitions,
        CodexAnalyticsRange range, DateTimeOffset now)
    {
        var latest = ordered.LastOrDefault(point => point.Timestamp < range.To);
        if (latest is null) return new("unknown", "noSamples", null, null, null, null, []);
        CodexQuotaForecast Missing(string reason, int count = 0) => new("unknown", reason, latest.Timestamp, latest.ResetsAt,
            latest.UsedPercent, latest.ResetCreditsAvailable, [], count);

        if (latest.Source != "appServer" || latest.Timestamp > now || now - latest.Timestamp > TimeSpan.FromMinutes(20))
            return Missing("noRecentLiveSample");
        if (latest.UsedPercent >= 100)
            return new("exhausted", null, latest.Timestamp, latest.ResetsAt, latest.UsedPercent, latest.ResetCreditsAvailable, []);
        if (latest.WindowMinutes is not (300 or 10080) || latest.ResetsAt is not { } next || next <= now)
            return Missing("nextResetUnknown");

        var span = TimeSpan.FromMinutes(latest.WindowMinutes == 300 ? 45 : 180);
        var horizon = latest.Timestamp - TimeSpan.FromMinutes(latest.WindowMinutes == 300 ? 180 : 720);
        var latestChange = transitions.LastOrDefault(change => change.After.Timestamp <= latest.Timestamp);
        if (latestChange is not null && latestChange.After.Timestamp > horizon)
            horizon = latestChange.After.Timestamp;
        var tail = ordered.Where(point => point.Timestamp >= horizon && point.Timestamp <= latest.Timestamp).ToArray();
        var rates = Rates(tail, span);
        if (rates.Length < 3) return Missing("insufficientRateHistory", rates.Length);
        var resetHours = Hours(next - latest.Timestamp);
        var available = Math.Max(0, 100 - latest.UsedPercent);
        var scenarios = new[] { ("slow", .25m), ("typical", .5m), ("fast", .75m) }
            .Select(choice =>
            {
                var pace = Quantile(rates, choice.Item2);
                decimal? until = available == 0 ? 0 : pace > 0 ? available / pace : null;
                return new CodexQuotaScenario(choice.Item1, Round(pace), Round(pace * 24),
                    until is { } hours ? ApproximateHours(hours) : null, until is null || until >= resetHours,
                    // The provider exposes a balance, without evidence of this window's reset terms.
                    latest.WindowMinutes == 10080 && latest.ResetCreditsAvailable is > 0 and var bank && pace > 0
                        ? ApproximateHours(bank * 100m / pace) : null);
            }).ToArray();
        return new("scenario", null, latest.Timestamp, next, latest.UsedPercent, latest.ResetCreditsAvailable, scenarios, rates.Length);
    }

    private static decimal[] Rates(CodexQuotaPoint[] points, TimeSpan span)
    {
        // Non-overlapping multi-sample windows dampen the noise of rounded account percentages.
        var paces = new List<decimal>();
        var first = 0;
        for (var index = 1; index < points.Length; index++)
        {
            var after = points[index];
            var before = points[first];
            if (HasBreak(points[index - 1], after) || after.Source != "appServer" || before.ResetsAt is null ||
                after.Timestamp >= before.ResetsAt || before.UsedPercent >= 100 || after.UsedPercent >= 100)
            {
                first = index;
                continue;
            }
            if (after.Timestamp - before.Timestamp < span) continue;
            paces.Add((after.UsedPercent - before.UsedPercent) / RawHours(after.Timestamp - before.Timestamp));
            first = index;
        }
        return paces.Order().ToArray();
    }

    private static decimal? Enough(decimal[] sorted, decimal p) => sorted.Length < 3 ? null : Round(Quantile(sorted, p));
    private static decimal Quantile(decimal[] sorted, decimal p)
    {
        var index = (sorted.Length - 1) * p;
        var lower = (int)index;
        return lower == sorted.Length - 1 ? sorted[lower] :
            sorted[lower] + (sorted[lower + 1] - sorted[lower]) * (index - lower);
    }

    private static decimal RawHours(TimeSpan elapsed) => (decimal)elapsed.TotalHours;
    private static decimal Hours(TimeSpan elapsed) => Round(RawHours(elapsed));
    private static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    private static decimal ApproximateHours(decimal value) => decimal.Round(value, 1, MidpointRounding.AwayFromZero);
    private sealed record Interval(CodexQuotaPoint From, CodexQuotaPoint To, decimal Delta, DateTimeOffset Period);
}
