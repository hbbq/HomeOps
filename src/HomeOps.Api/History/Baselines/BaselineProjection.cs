using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace HomeOps.Api.History.Baselines;

internal sealed record Quality(int Blocks, int Possible, int InHistory, int Slots, int ExpectedSlots,
    double NEff, string Confidence, string[] Reasons);

internal sealed record Baseline(string Type, int Version, double? Median, double? Q1, double? Q3,
    double? Mad, double? ActiveFraction);

internal sealed record Item(string Metric, string Unit, string Window, DateTimeOffset? At, DateTimeOffset? Start,
    DateTimeOffset? End, DateTimeOffset? Watermark, double? Observed, string Status, Baseline Baseline,
    double? Delta, double? AbsoluteDelta, double? RelativeDelta, double? Percentile,
    Change? Trend, Change? Shift, Quality Quality, string Evidence, string? Observation);

internal sealed record Manifest(int Version, DateTimeOffset AsOf, string Zone, string Scope, string Method,
    string Bounds, Input Input);

internal static class BaselineProjection
{
    internal const int Version = 1;
    internal const string Zone = "Europe/Stockholm";

    internal static (Item Item, Manifest Manifest) Project(Input input, DateTimeOffset asOf)
    {
        var reference = input.Reference;
        var blocks = reference.Blocks.Where(b => b.Value.HasValue && b.Exclusion is null && b.Weight > 0).ToArray();
        var support = Stats.Effective(blocks.Select(x => x.Weight));
        var digital = input.Start.HasValue || input.Window != "instant";
        var eligible = input.Status == "available" && input.Observed.HasValue && blocks.Length != 0;
        var stats = eligible ? Stats.Describe(blocks, reference.Type, input.Observed!.Value, digital) : null;
        var delta = input.Observed - stats?.Median;
        // A one-unit change should contribute at most 10% even at Q1. Also require the
        // middle half to stay within a factor of two of the denominator. No level ratios.
        var relative = digital && stats is { Q1: >= 10, Mad: > 0 } &&
            stats.Q1 >= stats.Median / 2 && stats.Q3 <= 2 * stats.Median
            ? delta / stats.Median : null;
        var reasons = reference.Reasons.ToList();
        if (eligible && stats!.Percentile is null)
            reasons.Add(support < 20 ? "fewBlocksForRank" : "zeroSpread");
        var quality = new Quality(blocks.Length, reference.Possible,
            reference.Blocks.Count(b => b.Exclusion != "prehistory"),
            reference.Blocks.Sum(x => x.Slots), reference.Blocks.Sum(x => x.ExpectedSlots),
            Round(support), reference.Confidence, reasons.Distinct().Order(StringComparer.Ordinal).ToArray());
        var baseline = new Baseline(reference.Type, Version, Clean(stats?.Median), Clean(stats?.Q1),
            Clean(stats?.Q3), Clean(stats?.Mad), Clean(stats?.ActiveFraction));

        var scope = input.Metric.Split('.')[0] switch
        {
            "codex" => "verifiedLocalResponses",
            "git" => "localReachableCommits",
            "wakatime" => "authorizedDurations",
            _ => "configuredSmhiStation"
        };
        var manifest = new Manifest(Version, asOf, Zone, scope, reference.Type switch
        {
            "allHours7d" => "Equal 24h blocks, uniform valid hours within each, minimum 18/24",
            "localTime7d" => "Equal daily medians at local time ±1h, minimum 2/3 hours or 6/8 quarter hours",
            _ => "Exact endpoints, age in local dates, weight 2^(-age/28), first cumulative quantile"
        }, digital ? "[start,end)" : "Point at end. Hourly triplets include both ends. Other blocks exclude end.", input);
        var key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest)));
        var item = new Item(input.Metric, input.Unit, input.Window, digital ? null : input.End, input.Start,
            digital ? input.End : null, input.Watermark, Clean(input.Observed), input.Status, baseline,
            Clean(delta), delta is { } d ? Round(Math.Abs(d)) : null,
            Clean(relative), Clean(stats?.Percentile), Normalize(input.Trend), Normalize(input.Shift), quality, key,
            eligible ? Observe(input, stats!.Median) : null);
        return (item, manifest);
    }

    private static double Round(double value) => Math.Round(value, 6, MidpointRounding.ToEven);
    private static double? Clean(double? value) => value.HasValue ? Round(value.Value) : null;
    private static Change? Normalize(Change? change) => change is null ? null : change with { Delta = Round(change.Delta) };

    private static string Observe(Input input, double median)
    {
        var label = input.Metric switch
        {
            "outdoor.temperature" => "Outdoor temperature",
            "outdoor.humidity" => "Outdoor relative humidity",
            "wind.speed" => "Wind speed",
            "pressure.seaLevel" => "Sea-level pressure",
            "codex.tokens" => "Verified Codex tokens",
            "codex.sessions" => "Responding Codex sessions",
            "git.commits" => "Local Git commits",
            "wakatime.seconds" => "WakaTime tracked seconds",
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        var window = input.Window switch
        {
            "1h" => " in the last hour",
            "4h" => " in the last four hours",
            "today" => " since local midnight",
            _ => ""
        };
        var basis = input.Reference.Type switch
        {
            "localTime7d" => "around this time over the previous seven days",
            "allHours7d" => "over the previous seven days",
            "weekly12w" => "for matching periods on this weekday",
            _ => "for matching periods across recent days"
        };
        string Value(double n) => n.ToString("#,0.###", CultureInfo.InvariantCulture)
            + (input.Window == "instant" ? " " + input.Unit : "");
        return $"{label}{window} measured {Value(input.Observed!.Value)}. The median {basis} was {Value(median)}.";
    }
}
