using System.Text.Json;

namespace HomeOps.Api.Operations;

// Normalize producer evidence without reading upstreams or inspecting episode state.
internal static partial class AttentionRules
{
    private sealed record Limits(double Alarm, double Recover, int Minutes = 0);
    private sealed record Settings(Limits Battery, Limits Quota, Limits Cpu, Limits Memory, Limits Disk,
        int ResidentFailedWakes, int AgentRecentHours, int OpenAiCostGraceHours, int ConfirmationSamples);
    private static readonly Settings Policy = LoadSettings();

    private static Settings LoadSettings()
    {
        using var doc = JsonDocument.Parse(OverviewSelection.Default.ManifestJson);
        return doc.RootElement.GetProperty("settings").Deserialize<Settings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    internal static bool HasOverviewRules(string source) => SystemName(source) != null;

    private static string? SystemName(string source) => source switch
    {
        "home" or "acquisition" or "weather" or "forecast" => "Home",
        "gitLocal" => "Workspace", "gitHub" => "GitHub", "wakaTime" => "WakaTime",
        "agentHistory" or "agentController" => "AgentController",
        "codexCapacity" => "Codex Capacity", "codexActivity" => "Codex Activity",
        "openAiUsage" => "OpenAI API", "services" => "BQ", "windows" => "Windows",
        "resident" => "Resident", "internet" => "Internet", "smhiWarnings" => "SMHI",
        "oddmint" or "oddmintBusiness" or "oddmintMode" => "Oddmint",
        _ => null
    };

    private static bool Current(string source, OperationsSourceSnapshot entry, OperationsSourceOptions options, DateTimeOffset now)
    {
        if (!options.Enabled || entry.Availability != "online" || entry.Data == null) return false;
        // Cost bucket end dates describe reporting, not authenticated retrieval.
        var marker = source == "openAiUsage" ? entry.LastSuccessAt : entry.LastObservationAt;
        return marker is { } sample && sample <= now && now - sample <= TimeSpan.FromSeconds(Math.Max(1, options.StaleAfterSeconds)) &&
            (entry.Status == "ready" || source == "openAiUsage" && entry.Status == "stale");
    }

    internal static IReadOnlyList<AttentionObservation> Evaluate(string source, OperationsSourceSnapshot entry,
        OperationsSourceOptions options, DateTimeOffset now)
    {
        if (SystemName(source) is not { } system) return [];
        if (source == "agentHistory" && entry.Availability == "online" &&
            entry.Data is AgentHistoryData { ScannedAt: { } scan })
        {
            // LatestAt is the last log record. A quiet log can still have been opened, identity checked,
            // and read through EOF this cycle. That scan verifies current membership of the rolling window.
            entry = entry with { LastObservationAt = scan, Status = "ready" };
        }
        var batch = new Batch(source, system, entry, options, now);
        var current = Current(source, entry, options, now);
        var quality = current ? "fresh" : entry.Status switch
        {
            "offline" when entry.SuccessfulStaleRead => "stale",
            "offline" => "unavailable", "stale" => "stale", _ => "unevaluable"
        };
        // For availability, an actual collection attempt is independent evidence of contact/failure.
        // A retained data payload can never advance a dependent domain rule during an outage.
        var partialGitHub = current && entry.Data is GitHubTelemetry git &&
            (git.AvailableRepositories < git.TrackedRepositories || git.SevenDayCommits == null);
        var sourceSignal = partialGitHub || quality is "unavailable" or "stale" ? "bad" : current ? "good" : "unknown";
        batch.Add("source", source, partialGitHub ? "Otillräcklig GitHub-täckning" : "Insamling otillgänglig eller inaktuell",
            sourceSignal, coverage: partialGitHub ? "limited" : quality,
            marker: partialGitHub ? entry.LastObservationAt : entry.LastAttemptAt);
        foreach (var rule in DependentRules(source))
        {
            // Initial failure still identifies every rule that could not run. This row has no entity verdict.
            batch.Add(rule, "$coverage", "", current ? "good" : "unknown", coverage: current ? "fresh" : quality,
                marker: current && source != "openAiUsage" ? entry.LastObservationAt : entry.LastAttemptAt);
        }
        if (!current) return batch.Rows;

        switch (entry.Data)
        {
            case HomeOperationsData home: batch.Home(home); break;
            case AcquisitionOperationsData acquisition: batch.Acquisition(acquisition); break;
            case SmhiWarningsData weather: batch.Warnings(weather); break;
            case GitHubTelemetry workflows: batch.Workflows(workflows); break;
            case LocalGitDevelopmentData local: batch.Git(local); break;
            case AgentControllerData agent:
                var count = agent.Stages.GetValueOrDefault("implementation_error");
                batch.Add("agentFailed", "implementation-error", $"Objekt med implementationsfel · {count}",
                    Flag(count > 0), severity: "error");
                break;
            case AgentHistoryData history: batch.AgentHistory(history); break;
            case CodexCapacityData capacity: batch.Capacity(capacity); break;
            case CodexActivityData codex:
                var disabled = options is CodexActivityOptions { IncludeAccountUsage: false };
                var missing = codex.Account is not { IsStale: false, LifetimeTokens: not null };
                batch.Add("account", "account", "Kontostatistik saknas eller är inaktuell",
                    disabled ? "na" : Flag(missing), coverage: disabled ? "notApplicable" : missing ? "limited" : "fresh");
                break;
            case OpenAiUsageData api: batch.OpenAi(api); break;
            case BqServicesData services: batch.Services(services); break;
            case WindowsData windows: batch.Windows(windows); break;
            case InternetData internet: batch.Internet(internet); break;
            case ResidentData resident: batch.Resident(resident); break;
            case OddmintBusinessData:
                foreach (var rule in OddmintGaps) batch.Gap(rule);
                break;
        }
        return batch.Rows;
    }

    private static string[] DependentRules(string source) => source switch
    {
        "home" => ["sensor", "battery"], "acquisition" => ["acquisition"], "smhiWarnings" => ["smhi"],
        "gitLocal" => ["gitConflict", "gitOperation", "gitIncomplete", "worktreeConflict"],
        "gitHub" => ["workflowFailure"], "agentController" => ["agentFailed"], "agentHistory" => ["agentRecurring"],
        "codexActivity" => ["account"], "codexCapacity" => ["quotaBlocked", "quotaFallback", "quota"],
        "openAiUsage" => ["costThreshold", "costCoverage", "openai.low-credit"], "services" => ["service"],
        "windows" => ["cpu", "memory", "disk"], "internet" => ["internet"],
        "resident" => ["runtime", "residentHealth", "residentWakes", "residentConnector"],
        "oddmintBusiness" => OddmintGaps, _ => []
    };

    private static readonly string[] OddmintGaps = ["oddmint.long-blocked", "oddmint.no-work",
        "oddmint.recurring-failures", "oddmint.source-block", "oddmint.budget-threshold"];

    internal static IReadOnlyList<AttentionObservation> OddmintMode(OperationsSourceSnapshot business,
        OperationsSourceSnapshot hq, OperationsSourceOptions businessOptions, OperationsSourceOptions hqOptions, DateTimeOffset now)
    {
        var hasBusiness = Current("oddmintBusiness", business, businessOptions, now);
        var hasHq = Current("oddmint", hq, hqOptions, now);
        string? mode = null;
        var selected = business;
        var settings = businessOptions;
        if (hasBusiness && business.Data is OddmintBusinessData b)
        {
            var paused = b.Finance is { ValueKind: JsonValueKind.Object } finance &&
                finance.TryGetProperty("automationBudget", out var budget) && budget.ValueKind == JsonValueKind.Object &&
                budget.TryGetProperty("paused", out var pause) && pause.ValueKind == JsonValueKind.True;
            mode = b.IsDemo ? "demo" : paused ? "paused" : b.Overview?.Mode;
            if (mode == null && b.Hq is { ValueKind: JsonValueKind.Object } section &&
                section.TryGetProperty("mode", out var value) && value.ValueKind == JsonValueKind.String)
                mode = value.GetString();
        }
        if (mode == null && hasHq && hq.Data is OddmintData fallback)
        {
            mode = !hasBusiness && fallback.IsDemo ? "demo" : fallback.Mode;
            selected = hq;
            settings = hqOptions;
        }
        var batch = new Batch("oddmintMode", "Oddmint", selected, settings, now);
        mode = mode?.ToLowerInvariant();
        batch.Add("oddmintMode", "mode", mode == "demo" ? "Verksamheten är i demoläge" : "Autonom verksamhet pausad",
            mode == null ? "unknown" : Flag(mode is "demo" or "paused"), marker: mode == null ? now : selected.LastObservationAt);
        return batch.Rows;
    }

    private static string Flag(bool value) => value ? "bad" : "good";
    private sealed partial class Batch(string source, string system, OperationsSourceSnapshot entry,
        OperationsSourceOptions options, DateTimeOffset now)
    {
        public List<AttentionObservation> Rows { get; } = [];
        private TimeSpan FreshFor => TimeSpan.FromSeconds(Math.Max(1, options.StaleAfterSeconds));

        public void Gap(string rule) => Add(rule, "*", "", "unknown", coverage: "unevaluable");

        public void Add(string rule, string entity, string text, string signal, string? project = null,
            string? coverage = null, string severity = "warning", DateTimeOffset? marker = null,
            int? samples = null, TimeSpan duration = default, TimeSpan? gap = null, DateTimeOffset? sourceTime = null,
            TimeSpan? freshFor = null)
        {
            var evidence = marker ?? entry.LastObservationAt ?? entry.LastAttemptAt ?? now;
            if (evidence > now || signal is "good" or "bad" or "hold" && now - evidence > (freshFor ?? FreshFor))
            {
                signal = "unknown";
                coverage = evidence > now ? "unevaluable" : "stale";
            }
            Rows.Add(new(rule, source, system, entity, project, text, severity, evidence.ToUniversalTime(), signal,
                coverage ?? (signal switch { "unknown" => "unevaluable", "na" => "notApplicable", _ => "fresh" }),
                samples ?? Policy.ConfirmationSamples, duration, gap ?? freshFor ?? FreshFor, sourceTime, freshFor ?? FreshFor));
        }
    }
}
