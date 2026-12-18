namespace HomeOps.Api.History.Baselines;

internal static class Stockholm
{
    internal static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");

    internal static DateTimeOffset? Match(DateTimeOffset anchor, int daysBack)
    {
        var local = TimeZoneInfo.ConvertTime(anchor, Zone);
        var date = local.DateTime.AddDays(-daysBack);
        if (Zone.IsInvalidTime(date)) return null;
        if (!Zone.IsAmbiguousTime(date)) return TimeZoneInfo.ConvertTimeToUtc(date, Zone);
        return Zone.GetAmbiguousTimeOffsets(date).Contains(local.Offset)
            ? new DateTimeOffset(date, local.Offset).ToUniversalTime() : null;
    }
}

internal sealed record Distribution(double Median, double Q1, double Q3, double Mad, double? Percentile,
    double? ActiveFraction);

internal static class Stats
{
    internal static double Median(IEnumerable<double> values) => Linear(values.Order().ToArray(), .5);

    private static double Linear(double[] sorted, double p)
    {
        var index = (sorted.Length - 1) * p;
        var lower = (int)index;
        return sorted[lower] + (index - lower) * (sorted[(int)Math.Ceiling(index)] - sorted[lower]);
    }

    internal static double Effective(IEnumerable<double> weights)
    {
        double sum = 0, squares = 0;
        foreach (var w in weights)
        {
            sum += w;
            squares += w * w;
        }
        return squares == 0 ? 0 : sum * sum / squares;
    }

    internal static Distribution Describe(Block[] blocks, string type, double observed, bool digital)
    {
        // A date contributes one unit of support, even when it contains 24 measurements.
        var samples = blocks.SelectMany(block =>
        {
            double[] values = type == "allHours7d" ? block.Values! : [block.Value!.Value];
            return values.Select(x => (Value: x, Weight: block.Weight / values.Length));
        }).OrderBy(x => x.Value).ToArray();
        var total = samples.Sum(x => x.Weight);
        var linear = !digital && samples.All(x => x.Weight == samples[0].Weight);

        double Quantile((double Value, double Weight)[] sorted, double p)
        {
            if (linear) return Linear(sorted.Select(x => x.Value).ToArray(), p);
            var remaining = p * total;
            foreach (var sample in sorted)
            {
                remaining -= sample.Weight;
                if (remaining <= 1e-12 * total) return sample.Value;
            }
            return sorted[^1].Value;
        }

        var median = Quantile(samples, .5);
        var deviations = samples.Select(x => (Value: Math.Abs(x.Value - median), x.Weight)).OrderBy(x => x.Value).ToArray();
        var mad = Quantile(deviations, .5);
        var rank = Effective(blocks.Select(x => x.Weight)) >= 20 && mad > 0
            ? 100 * samples.Sum(x => x.Weight * (x.Value < observed ? 1 : x.Value == observed ? .5 : 0)) / total
            : (double?)null;
        return new(median, Quantile(samples, .25), Quantile(samples, .75), mad, rank,
            digital ? samples.Where(x => x.Value > 0).Sum(x => x.Weight) / total : null);
    }
}
