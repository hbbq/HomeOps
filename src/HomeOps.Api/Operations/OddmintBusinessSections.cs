using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static partial class OddmintBusinessProjection
{
    // This is the display field mask for the Oddmint v1 contract.
    // Objects and arrays are allowed only at these paths. New fields require explicit review.
    private static readonly IReadOnlyDictionary<string, string[]> Fields = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["hq"] = Names("working queued completedToday failedToday lastActivityAt mode workPeriod oddtime activeMeetings meetingArrived monaBusy staff daily"),
        ["hq.staff"] = Names("name role officeState workState queued completedSevenDays failedSevenDays lastActivityAt"),
        ["hq.daily"] = Names("date started aiStarted completed failed canceled monaTurnsWithTokenEvidence inputTokens outputTokens"),
        ["operations"] = Names("ready waiting blocked ownerDecisions activeInitiatives inProgress done inbox board byArea blockers oldestWaitingUpdatedAt initiativesByStatus openDecisionsByType ownerActions boardDecisionsLastThirtyDays"),
        ["operations.byArea"] = Names("area inbox ready inProgress waiting board done blocked"),
        ["operations.blockers"] = Names("key count"),
        ["operations.initiativesByStatus"] = Names("key count"),
        ["operations.openDecisionsByType"] = Names("key count"),
        ["commercial"] = Names("discovered underEvaluation promoted dismissed productCandidates productStages analysisStages goLastThirtyDays noGoLastThirtyDays finishedLastThirtyDays publishedLastThirtyDays discoveredLastThirtyDays medianDiscoveryToDecisionHours medianGoToDeliveryHours discoveryToDecisionSamples goToDeliverySamples"),
        ["commercial.productStages"] = Names("key count"),
        ["commercial.analysisStages"] = Names("key count"),
        ["sources"] = Names("known approved pendingReview eligible verificationPending unavailable lastCheckedAt observedSources storedObservations lastFetchedAt waitingForSources collectionWindowStart pipIntervalOddDays novaIntervalOddDays"),
        ["content"] = Names("ideas stages packagesCompleted productionDeliveries ownerAccepted published deliveredLastThirtyDays acceptedLastThirtyDays publishedLastThirtyDays latestManualMetrics"),
        ["content.stages"] = Names("key count"),
        ["content.latestManualMetrics"] = Names("publication observedOn views watchHours averageViewSeconds subscribersGained revenue currency provenance"),
        ["finance"] = Names("environment reportedRevenue reportedOperatingCosts automationBudget aiUsage"),
        ["finance.reportedRevenue"] = Names("amount currency observedAt provenance"),
        ["finance.reportedOperatingCosts"] = Names("amount currency observedAt provenance"),
        ["finance.automationBudget"] = Names("policy paused resetsAt runs discoveryRuns recordedTokens reservedTokens recordedCachedInputTokens recordedUncachedInputTokens recordedOutputTokens incompleteRuns incompleteCacheRuns maxRuns maxDiscoveryRuns maxSecondsPerRun maxUnprocessedOpportunities maxTokensPerDay maxTokensPerRun novaIntervalOddDays pipIntervalOddDays unprocessedOpportunities needsApproval consecutiveFailures trialState trialStartsRemaining"),
        ["finance.aiUsage"] = Names("windowStart windowEnd startedRuns monaTurnsWithTokenEvidence inputTokens outputTokens cachedInputTokens providerReportedCosts runsWithoutProviderCost"),
        ["finance.aiUsage.providerReportedCosts"] = Names("currency amount reportedRuns"),
        ["quant"] = Names("enabled paused activeExperiments endedExperiments pausedExperiments strategyCount strategyVersions completedBacktests backtestCounts strategiesByCategory paperTrading historicalBacktests marketData dailyActivity reviews"),
        ["quant.backtestCounts"] = Names("queued running completed failed completedWithoutResult"),
        ["quant.strategiesByCategory"] = Names("market category strategies versions"),
        ["quant.paperTrading"] = Names("experimentId strategyVersionId strategyCategory market currency status startedAt endedAt nextSession virtualStartCapital virtualCash virtualCloseEquity lastValuationRecordedAt lastValuationSession simulatedRealized simulatedUnrealized returnPercent maximumDrawdownPercent exposurePercent simulatedFills simulatedCommission simulatedSlippage pendingSimulatedOrders lastValuationRetrospective staleHoldings marketDataProvenance equityHistory"),
        ["quant.paperTrading.equityHistory"] = Names("session virtualEquity retrospective"),
        ["quant.historicalBacktests"] = Names("backtestId strategyVersionId strategyCategory market currency completedAt period from through virtualStartCapital returnPercent maximumDrawdownPercent simulatedCosts virtualFinalEquity simulatedFills marketDataProvenance modeledArchiveTiming"),
        ["quant.marketData"] = Names("dailyObservations latestCollections"),
        ["quant.marketData.dailyObservations"] = Names("market provenance latestSession lastRetrievedAt latestClosedSession status observedSymbolsSevenCalendarDays"),
        ["quant.marketData.latestCollections"] = Names("market phase provider status attemptAt lastSuccessfulDataAt inserted corrections"),
        ["quant.dailyActivity"] = Names("date startedExperiments endedExperiments completedBacktests failedBacktests closingValuations retrospectiveClosingValuations"),
        ["quant.reviews"] = Names("queuedResearchRuns runningResearchRuns completedResearchRunsLastSevenDays failedResearchRunsLastSevenDays lastSuccessfulResearchAt lastRecordedTradingSession lastClosingAuditAt")
    };

    internal static JsonElement? Section(JsonElement snapshot, string name)
    {
        if (!snapshot.TryGetProperty(name, out var section) || section.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var output = new Utf8JsonWriter(buffer))
        {
            WriteObject(output, section, name, Fields[name]);
        }

        if (buffer.WrittenCount <= 2) return null;
        using var projected = JsonDocument.Parse(buffer.WrittenMemory);
        return projected.RootElement.Clone();
    }

    private static string[] Names(string names) => names.Split(' ');

    private static void WriteObject(Utf8JsonWriter output, JsonElement item, string path, string[] allowed)
    {
        output.WriteStartObject();
        foreach (var name in allowed)
        {
            if (!item.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Null)
            {
                output.WriteNull(name);
                continue;
            }

            var field = $"{path}.{name}";
            if (field == "hq.meetingArrived" && value.ValueKind == JsonValueKind.Array)
            {
                output.WriteStartArray(name);
                foreach (var role in value.EnumerateArray().Where(role =>
                             role.ValueKind == JsonValueKind.String && AllowedText("role", role)).Take(32))
                {
                    role.WriteTo(output);
                }
                output.WriteEndArray();
                continue;
            }

            if (Fields.TryGetValue(field, out var children))
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    output.WriteStartArray(name);
                    foreach (var child in value.EnumerateArray().Where(child => child.ValueKind == JsonValueKind.Object).Take(192))
                    {
                        WriteObject(output, child, field, children);
                    }
                    output.WriteEndArray();
                }
                else if (value.ValueKind == JsonValueKind.Object)
                {
                    output.WritePropertyName(name);
                    WriteObject(output, value, field, children);
                }
                continue;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False ||
                value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _) ||
                value.ValueKind == JsonValueKind.String && AllowedText(name, value))
            {
                output.WritePropertyName(name);
                value.WriteTo(output);
            }
        }
        output.WriteEndObject();
    }

    private static bool AllowedText(string name, JsonElement item)
    {
        var text = item.GetString()!;
        if (name.EndsWith("At", StringComparison.Ordinal) || name is "collectionWindowStart" or "windowStart" or "windowEnd")
        {
            return HasTimeZone(text) && item.TryGetDateTimeOffset(out _);
        }

        return name switch
        {
            "currency" => text.Length == 3 && text.All(letter => letter is >= 'A' and <= 'Z'),
            "experimentId" or "backtestId" or "strategyVersionId" or "publication" => IsOpaqueId(text),
            "date" or "session" or "from" or "through" or "nextSession" or "observedOn" or "latestSession" or
            "lastValuationSession" or "latestClosedSession" or "lastRecordedTradingSession" =>
                DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "oddtime" => OddmintOperationsSource.IsOddtime(text),
            "workPeriod" => text is "none" or "morning" or "lunch" or "afternoon",
            "name" => text.Length is >= 1 and <= 32 && text.All(letter => char.IsLetter(letter) || letter == ' '),
            "mode" or "environment" or "area" or "role" or "status" or "kind" or "category" or "market" or "stage" or "decision" or "key" or "officeState" or "workState" or
            "strategyCategory" or "provider" or "phase" or "policy" or "trialState" or "provenance" or "marketDataProvenance" =>
                text.Length is >= 1 and <= 36 && char.IsAsciiLetter(text[0]) && text.All(char.IsAsciiLetterOrDigit),
            _ => false
        };
    }
}
