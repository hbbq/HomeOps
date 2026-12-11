using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomeOps.Api.Operations;

namespace HomeOps.Api.Displays.Physical;

// Only presentation fields used by C2 belong here. Never serialize source objects directly.
internal static class C2DisplayProjection
{
    private const int ListLimit = 64;
    private const int HistoryLimit = 128;
    private const string Swedish = "sv-SE";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly StringComparer DisplayOrder = StringComparer.Create(CultureInfo.GetCultureInfo(Swedish), false);
    private static readonly HashSet<string> ClaudeWindows = new(StringComparer.Ordinal) { "five_hour", "seven_day" };
    private static readonly string[] AgentStages =
    [
        "queued_investigation", "queued_implementation", "awaiting_investigation_decision",
        "awaiting_implementation_decision", "implementation_error"
    ];
    private static readonly string[] ActivityPrefixes =
    [
        "agent:implement:", "availability:home:", "availability:weather:", "availability:smartThings:",
        "availability:smhi:", "availability:forecast:"
    ];

    internal static byte[] ProjectOverview(OperationsSnapshot snapshot)
    {
        var sources = new Dictionary<string, object>(StringComparer.Ordinal);
        var issues = snapshot.Attention?.Issues ?? [];
        foreach (var (key, source) in snapshot.Sources)
        {
            switch (key)
            {
                case "home":
                case "acquisition":
                case "weather":
                case "forecast":
                case "internet":
                case "gitLocal":
                case "gitHub":
                case "wakaTime":
                case "codexCapacity":
                case "codexActivity":
                case "openAiUsage":
                case "agentController":
                case "agentHistory":
                case "resident":
                case "services":
                case "oddmint":
                case "oddmintBusiness":
                case "smhiWarnings":
                    sources.Add(key, Envelope(source, ProjectData(key, source.Data, issues, snapshot.ServerTime)));
                    break;
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            snapshot.ServerTime,
            sources,
            activity = snapshot.Attention is null ? Activity(snapshot.Activity) : [],
            attention = snapshot.Attention is { } attention ? new
            {
                attention.Complete,
                issues = attention.Issues.Take(ListLimit).Select(Issue),
                activity = Activity(attention.Activity)
            } : null
        }, Json);
    }

    internal static byte[] ProjectClaude(ClaudeCapacitySnapshot snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = Envelope(snapshot.Source, snapshot.Source.Data is ClaudeCapacityData data
                ? ClaudeCapacity(data, snapshot.Source.LastObservationAt)
                : null)
        }, Json);

    private static object ClaudeCapacity(ClaudeCapacityData data, DateTimeOffset? observation)
    {
        var windows = data.Windows.Where(window => ClaudeWindows.Contains(window.Id) || window.ModelScope is not null)
            .DistinctBy(window => window.Id).ToArray();
        return new
        {
            windows = windows.Select(window => new
            {
                window.Id, window.UsedPercent, window.RemainingPercent, window.WindowMinutes, window.ResetsAt, window.Status,
                window.ModelScope
            }),
            history = windows.SelectMany(window => Sample(data.History.Where(point =>
                    point.WindowId == window.Id && point.Timestamp <= observation &&
                    (point.ResetsAt is { } reset && window.ResetsAt is { } currentReset
                        ? Math.Abs((reset - currentReset).TotalSeconds) <= 2
                        : point.ResetsAt == window.ResetsAt)), HistoryLimit, point => point.Timestamp))
                .Select(point => new { point.Timestamp, point.WindowId, point.UsedPercent, point.ResetsAt, point.Segment }),
            extraUsage = data.ExtraUsage is { } extra ? new
            {
                extra.IsEnabled, extra.UsedMinorUnits, extra.LimitMinorUnits, extra.UtilizationPercent,
                currency = Currency(extra.Currency) ? extra.Currency : null
            } : null
        };
    }

    internal static byte[] SerializeProfiles(byte[] original, string profileId)
    {
        using var document = JsonDocument.Parse(original);
        var root = document.RootElement;
        var profiles = OperationsJson.Required(root, "profiles", JsonValueKind.Array);
        var selected = profiles.EnumerateArray().Where(profile =>
            OperationsJson.RequiredText(profile, "id", 64) == profileId).ToArray();
        if (selected.Length != 1)
            throw new InvalidDataException("Expected one matching physical display profile.");

        var settings = OperationsJson.Required(root, "presentation", JsonValueKind.Object);
        var presentation = new JsonObject();
        foreach (var key in new[] { "wakaTimeProjects", "activityGroupMinutes", "capacityLowPercent",
                     "capacityPaceTolerance", "activityImplementationLimit", "activityRestartLimit", "activityPriorityHours" })
        {
            if (settings.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var number))
                presentation[key] = number;
        }

        var aliases = new JsonObject();
        if (settings.TryGetProperty("openAiProjectAliases", out var configuredAliases) &&
            configuredAliases.ValueKind == JsonValueKind.Object)
        {
            foreach (var alias in configuredAliases.EnumerateObject().Take(ListLimit))
            {
                if (IsProjectId(alias.Name) && alias.Value.ValueKind == JsonValueKind.String &&
                    DisplayText(alias.Value.GetString()) is { } name)
                {
                    aliases[ProjectId(alias.Name)!] = name;
                }
            }
        }
        presentation["openAiProjectAliases"] = aliases;

        var profile = selected[0];
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = Number(root, "schemaVersion"),
            statusHeight = Number(root, "statusHeight"),
            gap = Number(root, "gap"),
            padding = Number(root, "padding"),
            presentation,
            profiles = new[]
            {
                new
                {
                    id = profileId,
                    columns = OperationsJson.Required(profile, "columns", JsonValueKind.Array).EnumerateArray()
                        .Select(LayoutWeight),
                    rows = OperationsJson.Required(profile, "rows", JsonValueKind.Array).EnumerateArray()
                        .Select(LayoutWeight),
                    groups = OperationsJson.Required(profile, "groups", JsonValueKind.Array).EnumerateArray()
                        .Select(group => new
                        {
                            column = Number(group, "column"), row = Number(group, "row"),
                            columnSpan = Number(group, "columnSpan"), rowSpan = Number(group, "rowSpan"),
                            axis = OperationsJson.RequiredText(group, "axis", 10),
                            widgets = OperationsJson.Required(group, "widgets", JsonValueKind.Array).EnumerateArray()
                                .Select(widget => new
                                {
                                    id = OperationsJson.RequiredText(widget, "id", 64),
                                    variant = OperationsJson.RequiredText(widget, "variant", 32),
                                    weight = Number(widget, "weight")
                                })
                        })
                }
            }
        }, Json);
    }

    private static decimal Number(JsonElement parent, string name) =>
        LayoutWeight(OperationsJson.Required(parent, name, JsonValueKind.Number));

    private static decimal LayoutWeight(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number :
            throw new InvalidDataException("A display profile layout weight is invalid.");

    private static object Envelope(OperationsSourceSnapshot source, object? data) => new
    {
        source.Status, source.Availability, source.Freshness, source.LastObservationAt, data
    };

    private static object? ProjectData(string key, object? value, IReadOnlyList<AttentionIssue> issues, DateTimeOffset now) =>
        (key, value) switch
        {
            ("home", HomeOperationsData data) => new { measurements = Measurements(data, issues, now) },
            ("weather", WeatherOperationsData data) => new
            {
                measurements = data.Measurements.Where(point => point.Kind is "temperature" or "wind-speed")
                    .DistinctBy(point => point.Kind).Select(point => new { point.Kind, point.Value, point.Stale })
            },
            ("forecast", ForecastOperationsData data) => new
            {
                periods = data.Periods.Where(period => period.ValidTime >= now.AddHours(-1))
                    .OrderBy(period => period.ValidTime).Take(2).Select(period => new
                    {
                        period.ValidTime, period.WeatherSymbol, period.WindSpeedMetersPerSecond
                    })
            },
            ("acquisition", AcquisitionOperationsData data) => new
            {
                integrations = data.Integrations.Where(item => item.Id == "smartThings").Take(1)
                    .Select(item => new { item.Id, item.Status })
            },
            ("internet", InternetData data) => new { data.State, data.Checking, data.ResponseTimeMs },
            ("gitLocal", LocalGitDevelopmentData data) => LocalGit(data),
            ("gitHub", GitHubTelemetry data) => new
            {
                data.Coverage,
                days = data.Days.OrderByDescending(day => day.Date).Take(7).Select(day => new { day.Date, day.Commits })
            },
            ("wakaTime", WakaTimeData data) => WakaTime(data),
            ("codexActivity", CodexActivityData data) => CodexActivity(data),
            ("codexCapacity", CodexCapacityData data) => CodexCapacity(data, now),
            ("openAiUsage", OpenAiUsageData data) => OpenAi(data),
            ("agentController", AgentControllerData data) => new
            {
                data.Blocked,
                stages = AgentStages.Where(data.Stages.ContainsKey).ToDictionary(stage => stage, stage => data.Stages[stage])
            },
            ("agentHistory", AgentHistoryData data) => AgentHistory(data),
            ("resident", ResidentData data) => Resident(data),
            ("services", BqServicesData data) => new
            {
                services = data.Services.OrderBy(service => service.Name, DisplayOrder).Take(ListLimit)
                    .Select(service => new
                    {
                        name = DisplayText(service.Name), service.Running, service.Management,
                        service.Readiness, service.Expected, service.UnmanagedCount
                    })
            },
            ("oddmint", OddmintData data) => new { data.IsDemo, mode = OddmintMode(data.Mode) },
            ("oddmintBusiness", OddmintBusinessData data) => Oddmint(data),
            ("smhiWarnings", SmhiWarningsData data) => new
            {
                warnings = data.Warnings.Where(warning => warning.EndsAt is null || warning.EndsAt > now)
                    .OrderByDescending(warning => warning.PublishedAt).Take(ListLimit)
                    .Select(warning => new { id = OpaqueId(warning.Id), warning.PublishedAt, warning.EndsAt })
            },
            _ => null
        };

    private static IEnumerable<object> Measurements(HomeOperationsData data, IReadOnlyList<AttentionIssue> issues, DateTimeOffset now)
    {
        var lowBatteries = issues.Where(issue => issue.Rule == "battery").Select(issue => issue.Entity)
            .ToHashSet(StringComparer.Ordinal);
        return data.Measurements.Where(point => point.Kind == "temperature" ||
                point.Kind == "battery" && lowBatteries.Contains(point.PointId.ToString(CultureInfo.InvariantCulture)))
            .Take(ListLimit).Select(point => new
            {
                point.PointId, point.DeviceId, point.Kind, point.Value, point.Stale, point.ObservationStatus,
                deviceName = point.Kind == "temperature" ? DisplayText(point.DeviceName) : null,
                pointName = point.Kind == "temperature" ? DisplayText(point.PointName) : null,
                history = point.Kind == "temperature"
                    ? Sample(point.History.Where(sample => sample.Timestamp >= now.AddDays(-1) && sample.Timestamp <= now),
                        48, sample => sample.Timestamp).Select(sample => new { sample.Timestamp, sample.Value })
                    : []
            });
    }

    private static object LocalGit(LocalGitDevelopmentData data) => new
    {
        data.HistoryComplete,
        repositories = data.Repositories.OrderBy(repo => repo.Name, DisplayOrder).Take(ListLimit).Select(repo => new
        {
            name = DisplayText(repo.Name),
            worktrees = repo.Worktrees.Where(tree => tree.Kind == "primary").Take(1).Select(tree => new
            {
                tree.Kind, tree.Status, tree.UpstreamStatus, tree.Ahead, tree.UntrackedFiles,
                tree.ConflictedFiles, tree.Operation
            })
        }),
        days = data.Days.OrderByDescending(day => day.Date).Take(7).Select(day => new { day.Date, day.Commits })
    };

    private static object WakaTime(WakaTimeData data) => new
    {
        data.TodaySeconds, data.SevenDaySeconds, data.Complete,
        projectBreakdownComplete = data.ProjectBreakdownComplete == true && data.ProjectBreakdown?.Length <= ListLimit,
        days = data.Days.OrderByDescending(day => day.Date).Take(7).Select(day => new { day.Date, day.Seconds }),
        projectBreakdown = data.ProjectBreakdown is { } full ? WakaProjects(full) : null,
        projects = data.ProjectBreakdown is null ? WakaProjects(data.Projects) : null
    };

    private static IEnumerable<object> WakaProjects(WakaTimeDuration[] projects) =>
        projects.OrderByDescending(item => item.Seconds).Take(ListLimit)
            .Select(item => new { name = DisplayText(item.Name), item.Seconds });

    private static object CodexActivity(CodexActivityData data) => new
    {
        data.IsComplete, data.TodaySessions, data.SevenDaySessions, data.TodayTokens, data.SevenDayTokens,
        projects = Dimensions(data.Projects),
        models = Dimensions(data.Models),
        reasoning = Dimensions(data.Reasoning),
        days = data.Days.OrderByDescending(day => day.Date).Take(7).Select(day => new { day.Date, day.Sessions, day.Tokens }),
        account = data.Account is { } account ? new
        {
            account.LifetimeTokens, account.IsStale,
            days = account.Days?.OrderByDescending(day => day.Date).Take(30).Select(day => new { day.Date, day.Tokens })
        } : null
    };

    private static IEnumerable<object> Dimensions(CodexActivityDimension[] values) =>
        values.OrderByDescending(row => row.Tokens).Take(ListLimit).Select(row => new
        {
            name = DisplayText(row.Name), row.Tokens
        });

    private static object CodexCapacity(CodexCapacityData data, DateTimeOffset now)
    {
        var primary = data.Windows.FirstOrDefault(window => window.RemainingPercent is >= 0 and <= 100 && window.ResetsAt > now)
            ?? data.Windows.FirstOrDefault();
        return new
        {
            data.Source, data.ResetCreditsAvailable, data.OrdinaryUsageAllowed,
            windows = primary is null ? [] : new[]
            {
                new { id = OpaqueId(primary.Id), label = DisplayText(primary.Label), primary.UsedPercent,
                    primary.RemainingPercent, primary.WindowMinutes, primary.ResetsAt }
            },
            history = primary is null ? [] : Sample(data.History.Where(point => point.WindowId == primary.Id &&
                    point.Timestamp <= now && point.ResetsAt is { } reset && primary.ResetsAt is { } currentReset &&
                    Math.Abs((reset - currentReset).TotalSeconds) <= 2), HistoryLimit, point => point.Timestamp)
                .Select(point => new
                {
                    point.Timestamp, windowId = OpaqueId(point.WindowId), point.UsedPercent, point.ResetsAt
                }),
            credits = data.Credits is { } credits ? new { credits.Unlimited, credits.Balance } : null
        };
    }

    private static object OpenAi(OpenAiUsageData data) => new
    {
        today = Money(data.Today), lastSevenDays = Money(data.LastSevenDays),
        lastThirtyDays = Money(data.LastThirtyDays), monthToDate = Money(data.MonthToDate),
        data.TodayTokens, data.TodayTokensComplete,
        coverage = new { data.Coverage.Today, data.Coverage.LastSevenDays, data.Coverage.LastThirtyDays, data.Coverage.MonthToDate },
        projectCatalog = new { data.ProjectCatalog.Status },
        days = data.Days.OrderBy(day => day.Date).TakeLast(30).Select(day =>
            new { day.Date, day.Reported, amounts = Money(day.Amounts) }),
        projectReports = data.ProjectReports
            .OrderByDescending(report => report.Kind is "default" or "unknown" or "unattributed")
            .ThenByDescending(report => report.MonthToDate.Select(amount => Math.Abs(amount.Amount)).DefaultIfEmpty().Max())
            .Take(ListLimit).Select(report => new
            {
                id = ProjectId(report.Id),
                name = !IsProjectId(report.Name) ? DisplayText(report.Name) ?? "Unknown" :
                    "Project " + OpaqueId(report.Name)[..7],
                report.Kind,
                today = Money(report.Today), lastSevenDays = Money(report.LastSevenDays),
                monthToDate = Money(report.MonthToDate), lastThirtyDays = Money(report.LastThirtyDays),
                monthShare = report.MonthShare.Where(share => Currency(share.Currency)).Take(8)
                    .Select(share => new { share.Currency, share.Fraction })
            })
    };

    private static IEnumerable<object> Money(OpenAiMoney[] amounts) =>
        amounts.Where(amount => Currency(amount.Currency)).Take(8).Select(amount => new { amount.Currency, amount.Amount });

    private static bool Currency(string? value) => value is { Length: 3 } && value.All(char.IsAsciiLetterUpper);

    private static object AgentHistory(AgentHistoryData data) => new
    {
        data.WorkObservedAt, data.IdleConfirmed, data.HasCompleteToday, data.HasCompleteSevenDays,
        active = data.Active.Take(ListLimit).Select(run => new { run.Stage, project = Subject(run.Project), run.StartedAt }),
        today = new { data.Today.Steps, data.Today.Implementations },
        lastSevenDays = new { data.LastSevenDays.Steps, data.LastSevenDays.Implementations }
    };

    private static object Resident(ResidentData data) => new
    {
        data.RuntimeStatus, data.EnabledCount,
        instances = data.Instances.Where(instance => instance.Enabled).OrderBy(instance => instance.Name, DisplayOrder)
            .Take(ListLimit).Select(instance => new
            {
                id = OpaqueId(instance.Id), name = DisplayText(instance.Name) ?? "Resident instance",
                instance.Enabled, instance.Running, instance.Health, instance.Activity, instance.LastWakeAt,
                instance.WakesToday, instance.WakesSevenDays, instance.TodayTokens, instance.SevenDayTokens
            })
    };

    private static object Oddmint(OddmintBusinessData data)
    {
        var overview = data.Overview;
        var hqMode = ReadProperty(data.Hq, "mode");
        var mode = OddmintMode(overview?.Mode ?? (hqMode is { ValueKind: JsonValueKind.String } value ? value.GetString() : null));
        var paused = ReadProperty(ReadProperty(data.Finance, "automationBudget"), "paused")?.ValueKind == JsonValueKind.True;
        return new
        {
            data.IsDemo,
            overview = new
            {
                mode = paused ? "paused" : mode,
                working = overview?.Working ?? ReadCount(data.Hq, "working"),
                staffCount = overview?.StaffCount ?? (ReadProperty(data.Hq, "staff") is { ValueKind: JsonValueKind.Array } staff
                    ? staff.GetArrayLength() : null),
                queued = overview?.Queued ?? ReadCount(data.Hq, "queued"),
                blocked = overview?.Blocked ?? ReadCount(data.Operations, "blocked"),
                ownerDecisions = overview?.OwnerDecisions ?? ReadCount(data.Operations, "ownerDecisions"),
                activeInitiatives = overview?.ActiveInitiatives ?? ReadCount(data.Operations, "activeInitiatives"),
                completedToday = overview?.CompletedToday ?? ReadCount(data.Hq, "completedToday"),
                completedSevenDays = overview?.CompletedSevenDays
            }
        };
    }

    private static string? OddmintMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "manual" => "manual", "assisted" => "assisted", "autonomous" => "autonomous",
        "paused" => "paused", "demo" => "demo", _ => null
    };

    private static JsonElement? ReadProperty(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value) ? value : null;

    private static int? ReadCount(JsonElement? element, string name) =>
        ReadProperty(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) &&
        count >= 0 ? count : null;

    private static object Issue(AttentionIssue issue) => new
    {
        id = OpaqueId(issue.Id), episodeId = OpaqueId(issue.EpisodeId), issue.Rule, issue.System, issue.Severity,
        project = issue.Rule == "residentConnector" && issue.Project is { } instance ? OpaqueId(instance) : Subject(issue.Project),
        entity = issue.Rule switch
        {
            "battery" when int.TryParse(issue.Entity, NumberStyles.None, CultureInfo.InvariantCulture, out _) => issue.Entity,
            "acquisition" when issue.Entity == "smartThings" => issue.Entity,
            "residentWakes" => OpaqueId(issue.Entity),
            _ => null
        },
        text = DisplayText(issue.Text, 160) ?? "Attention required",
        issue.FirstObservedAt, issue.ConfirmedAt, issue.Coverage, issue.Freshness
    };

    private static object[] Activity(IReadOnlyList<OperationsEvent> events) =>
        events.Take(128).Select(item => new
        {
            id = EventId(item),
            episodeId = item.EpisodeId is { } episode ? OpaqueId(episode) : null,
            item.Source, item.Type, item.SourceTime, item.ObservedAt, item.Severity, item.Origin,
            project = Subject(item.Project),
            text = DisplayText(item.Text, 160) ?? "Activity recorded"
        }).ToArray();

    private static string EventId(OperationsEvent item)
    {
        if (item.Source == "smhiWarnings" && item.Type == "weatherWarning" &&
            item.Id.StartsWith("smhi-warning:", StringComparison.Ordinal) && item.Id.LastIndexOf(':') > "smhi-warning:".Length)
        {
            var id = item.Id["smhi-warning:".Length..item.Id.LastIndexOf(':')];
            return $"smhi-warning:{OpaqueId(id)}:{OpaqueId(item.Id)}";
        }
        var prefix = ActivityPrefixes.FirstOrDefault(prefix => item.Id.StartsWith(prefix, StringComparison.Ordinal)) ?? "";
        var suffix = item.Id.EndsWith(":recovered", StringComparison.Ordinal) ? ":recovered" : "";
        return prefix + OpaqueId(item.Id) + suffix;
    }

    private static IEnumerable<T> Sample<T>(IEnumerable<T> values, int limit, Func<T, DateTimeOffset> time)
    {
        var ordered = values.OrderBy(time).ToArray();
        if (ordered.Length <= limit) return ordered;
        // Keep both ends of a visible time series while bounding SVG and payload size.
        return Enumerable.Range(0, limit).Select(index => ordered[(int)((long)index * (ordered.Length - 1) / (limit - 1))]);
    }

    private static string? Subject(string? value) => DisplayText(value?.Split('/').Last());

    private static string? DisplayText(string? value, int limit = 80)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (text.Any(char.IsControl) || text.Contains("sk-", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("waka_", StringComparison.OrdinalIgnoreCase) || text.Contains("://", StringComparison.Ordinal) ||
            text.Contains('\\'))
            return null;
        return text.Length <= limit ? text : text[..limit];
    }

    private static string OpaqueId(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 8)).ToLowerInvariant();

    private static bool IsProjectId(string value) => value.StartsWith("proj_", StringComparison.OrdinalIgnoreCase);

    private static string? ProjectId(string? value) =>
        IsProjectId(value ?? "") ? "proj_" + OpaqueId(value!) : null;
}
