using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexCreditRate(string Model, string Speed, DateTimeOffset From, DateTimeOffset? To,
    decimal Input, decimal CachedInput, decimal Output);
internal sealed record CodexCreditRateCardInfo(string Version, string SourceUrl, DateOnly VerifiedOn, string Basis,
    IReadOnlyList<CodexCreditRate> Rates);

internal static class CodexCreditRateCard
{
    internal const string Metric = "estimatedCredits";
    internal const string SqlFunction = "codex_credit_estimate";
    private const string Standard = "standard";
    private static readonly DateTimeOffset Gpt62 = Utc(2026, 11, 17);
    // The published 3x purchased-credit promotion ends at midnight Pacific time.
    private static readonly DateTimeOffset UltrafastChange = Utc(2027, 3, 1).AddHours(8);
    private static readonly DateTimeOffset Gpt56Changes = Utc(2026, 7, 30);
    private static readonly DateTimeOffset Verified = Utc(2026, 12, 4);

    internal static readonly CodexCreditRateCardInfo Info = new(
        "openai-codex-credits-2026-12-04",
        "https://learn.chatgpt.com/docs/pricing?codex-pricing-plans=individual#token-rates",
        DateOnly.FromDateTime(Verified.UtcDateTime),
        "publishedPurchasedCredits",
        BuildRates());

    private static readonly Dictionary<(string Model, string Speed), CodexCreditRate[]> ByModel =
        Info.Rates.GroupBy(rate => (rate.Model, rate.Speed)).ToDictionary(group => group.Key, group => group.ToArray());

    private static IReadOnlyList<CodexCreditRate> BuildRates()
    {
        // Standard rates are the published paid-credit rates for these Codex models.
        // Codex release dates bound the estimate to a known model's availability.
        var rates = new List<CodexCreditRate>();
        Add("gpt-6.2-astra", Gpt62, 200m, 10m, 1000m, fastFrom: Gpt62, ultrafastFrom: Gpt62, ultrafast: 3m);
        Add("gpt-6.2-sol", Gpt62, 50m, 2.5m, 250m, fastFrom: Gpt62, ultrafastFrom: Gpt62, ultrafast: 3m);
        Add("gpt-6-astra", Utc(2026, 9, 3), 250m, 25m, 1250m, fastFrom: Utc(2026, 9, 3),
            ultrafastFrom: Utc(2026, 10, 6), ultrafast: 6m);
        Add("gpt-6.1-sol", Utc(2026, 9, 29), 50m, 2.5m, 250m, fastFrom: Utc(2026, 9, 29),
            ultrafastFrom: Utc(2026, 10, 8), ultrafast: 6m);
        Add("gpt-6.1-terra", Utc(2026, 10, 26), 25m, 1.25m, 125m, fastFrom: Utc(2026, 10, 26));
        Add("gpt-6-sol", Utc(2026, 9, 22), 50m, 5m, 250m, fastFrom: Utc(2026, 9, 22));
        Add("gpt-6-luna", Utc(2026, 9, 22), 2.5m, 0.25m, 12.5m, fastFrom: Utc(2026, 9, 22));
        Add("gpt-5.6-terra", Gpt56Changes, 50m, 5m, 300m);
        Add("gpt-5.6-luna", Gpt56Changes, 5m, 0.5m, 30m);
        // OpenAI confirmed the promotion through at least Nov 21 and confirmed its end by this snapshot.
        // Leave the intervening dates uncovered because the exact effective end was not published.
        rates.Add(new("gpt-5.6-sol", Standard, Utc(2026, 8, 22), Utc(2026, 11, 22), 100m, 10m, 500m));
        Add("gpt-5.6-sol", Verified, 125m, 12.5m, 750m);
        return rates.AsReadOnly();

        void Add(string model, DateTimeOffset from, decimal input, decimal cached, decimal output,
            DateTimeOffset? fastFrom = null, DateTimeOffset? ultrafastFrom = null, decimal ultrafast = 0)
        {
            rates.Add(new(model, Standard, from, null, input, cached, output));
            if (fastFrom is { } fast)
                rates.Add(new(model, "fast", fast, null, input * 2m, cached * 2m, output * 2m));
            if (ultrafastFrom is not { } ultra) return;
            var promoEnd = ultrafast == 3m ? UltrafastChange : (DateTimeOffset?)null;
            rates.Add(new(model, "ultrafast", ultra, promoEnd, input * ultrafast, cached * ultrafast, output * ultrafast));
            if (promoEnd is { } next)
                rates.Add(new(model, "ultrafast", next, null, input * 6m, cached * 6m, output * 6m));
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    internal static void Register(SqliteConnection connection) =>
        connection.CreateFunction<string?, string?, long?, string, long, long, long, double?>(SqlFunction,
            (model, speed, atMs, day, input, cached, output) =>
                (double?)Estimate(model, speed, atMs, day, input, cached, output), isDeterministic: true);

    internal static decimal? Estimate(string? model, string? speed, long? atMs, string day,
        long input, long cachedInput, long output)
    {
        if (model is null || !ByModel.TryGetValue((model, string.IsNullOrEmpty(speed) ? Standard : speed), out var rates))
            return null;

        var archived = atMs is null;
        DateTimeOffset start;
        if (archived)
        {
            if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return null;
            start = new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        }
        else start = DateTimeOffset.FromUnixTimeMilliseconds(atMs!.Value);

        foreach (var rate in rates)
        {
            // A whole archived UTC day may straddle a non-midnight price change.
            // In that case the timed responses are needed to price it.
            if (start < rate.From ||
                rate.To is { } end && (start >= end || archived && start.AddDays(1) > end))
                continue;
            return ((input - cachedInput) * rate.Input + cachedInput * rate.CachedInput + output * rate.Output) / 1_000_000m;
        }
        return null;
    }
}
