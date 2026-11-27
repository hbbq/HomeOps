using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static partial class OddmintBusinessProjection
{
    private static readonly IReadOnlyDictionary<string, string> EventText = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["initiativeOpened"] = "Ett nytt initiativ öppnades.",
        ["initiativeCompleted"] = "Ett initiativ slutfördes.",
        ["boardDecision"] = "Ett styrelsebeslut registrerades.",
        ["productGo"] = "Ett produktinitiativ fick klartecken.",
        ["productNoGo"] = "Ett produktinitiativ avvisades.",
        ["opportunityPromoted"] = "En möjlighet gick vidare till produktbedömning.",
        ["opportunityDismissed"] = "En produktmöjlighet avvisades.",
        ["ownerDecisionWaiting"] = "Ett nytt ärende väntar på ägarbeslut.",
        ["contentProductionDelivered"] = "En innehållsproduktion levererades.",
        ["contentPackageCompleted"] = "Ett innehållspaket blev klart för produktion.",
        ["contentAccepted"] = "En innehållsproduktion accepterades.",
        ["contentPublished"] = "En innehållsproduktion registrerades som publicerad.",
        ["quantExperimentStarted"] = "Ett paper trading-experiment startade.",
        ["quantExperimentEnded"] = "Ett paper trading-experiment avslutades.",
        ["quantBacktestCompleted"] = "Ett historiskt backtest slutfördes.",
        ["quantBacktestFailed"] = "Ett historiskt backtest misslyckades.",
        ["quantFirstValuation"] = "Ett paper trading-experiment fick sin första värdering."
    };

    private static readonly IReadOnlyDictionary<string, string> Areas = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["operations"] = "Operations",
        ["commercial"] = "Commercial",
        ["sources"] = "Sources",
        ["development"] = "Development",
        ["quant"] = "Quant Lab",
        ["content"] = "Content Studio"
    };

    internal static IReadOnlyList<OperationsEvent> Events(JsonElement snapshot, DateTimeOffset observedAt, DateTimeOffset now)
    {
        if (!snapshot.TryGetProperty("events", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<OperationsEvent>();
        foreach (var row in rows.EnumerateArray().Take(128))
        {
            if (row.ValueKind != JsonValueKind.Object || Text(row, "id") is not { } id ||
                !IsOpaqueId(id) ||
                Text(row, "type") is not { } type || !EventText.TryGetValue(type, out var message) ||
                Text(row, "area") is not { } section || !Areas.TryGetValue(section, out var area) ||
                Text(row, "severity") is not ("info" or "warning") ||
                !row.TryGetProperty("occurredAt", out var timestamp) || timestamp.ValueKind != JsonValueKind.String ||
                !timestamp.TryGetDateTimeOffset(out var eventTime) || !HasTimeZone(timestamp.GetString()) ||
                eventTime < now.AddDays(-30) || eventTime > observedAt.AddSeconds(1) || eventTime > now.AddMinutes(1))
            {
                continue;
            }

            result.Add(new($"oddmint-business:{id.ToLowerInvariant()}", "oddmintBusiness", area, type,
                eventTime.ToUniversalTime(), now, Text(row, "severity")!, message, "event"));
        }

        return result.OrderByDescending(item => item.SourceTime).DistinctBy(item => item.Id).Take(48).ToArray();
    }

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsOpaqueId(string id)
    {
        if (id.Length == 30 && id.StartsWith("quant-", StringComparison.Ordinal))
        {
            id = id[6..];
        }
        return id.Length is >= 20 and <= 64 && id.All(char.IsAsciiHexDigit);
    }

    private static bool HasTimeZone(string? value) =>
        value is not null && value.Contains('T') &&
        (value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-');
}
