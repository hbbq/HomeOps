using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;

namespace HomeOps.Api.Operations;

internal static class CodexActivityShadowReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task SaveAsync(string? configuredPath, IHostEnvironment environment, DateTimeOffset now,
        CodexActivityData legacy, CodexActivityData shared, long rolloutBytes, long checkpointBytes,
        TimeSpan legacyRead, TimeSpan sharedRead, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return;
        var path = Path.GetFullPath(configuredPath, environment.ContentRootPath);
        var webRoot = (environment as IWebHostEnvironment)?.WebRootPath ??
            Path.Combine(environment.ContentRootPath, "wwwroot");
        var relative = Path.GetRelativePath(webRoot, path);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Shadow reports must be kept outside the web root.");

        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        if (!CodexLocalPath.IsDirectory(parent) ||
            File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("The shadow report location is unavailable.");

        var report = Compare(now, legacy, shared, rolloutBytes, checkpointBytes, legacyRead, sharedRead);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                32 * 1024, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(stream, report, Json, token);
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    internal static object Compare(DateTimeOffset now, CodexActivityData legacy, CodexActivityData shared,
        long rolloutBytes, long checkpointBytes, TimeSpan legacyRead, TimeSpan sharedRead)
    {
        var older = legacy.ComparisonDays.ToDictionary(day => day.Date);
        var newer = shared.ComparisonDays.ToDictionary(day => day.Date);
        var first = CodexActivityProjection.HistoryStart(now);
        var daily = Enumerable.Range(0, CodexActivityProjection.HistoryDays).Select(index =>
        {
            var date = first.AddDays(index);
            var left = older.GetValueOrDefault(date);
            var right = newer.GetValueOrDefault(date);
            return new
            {
                date, legacyPartial = left?.Partial, sharedPartial = right?.Partial,
                tokens = Tokens(left?.Breakdown, right?.Breakdown),
                projects = Projects(left?.Projects ?? [], right?.Projects ?? [])
            };
        }).ToArray();

        return new
        {
            schemaVersion = 1, asOf = now, timeZone = "Europe/Stockholm",
            legacyComplete = legacy.IsComplete, sharedComplete = shared.IsComplete,
            sharedObservedThrough = shared.ObservedThrough, sharedCoverageReasons = shared.CoverageReasons,
            legacyFourteenDaysComplete = legacy.FourteenDayHistoryComplete,
            sharedFourteenDaysComplete = shared.FourteenDayHistoryComplete,
            today = Tokens(legacy.TodayBreakdown, shared.TodayBreakdown),
            sevenDays = Tokens(legacy.SevenDayBreakdown, shared.SevenDayBreakdown),
            fourteenDaysSubtotal = Tokens(Sum(older.Values), Sum(newer.Values)),
            legacyDaysWithAmounts = older.Values.Count(day => day.Breakdown is not null),
            sharedDaysWithAmounts = newer.Values.Count(day => day.Breakdown is not null),
            sevenDayProjects = Projects(legacy.Projects, shared.Projects),
            daily,
            resource = new
            {
                legacyRolloutBytes = rolloutBytes, legacyCheckpointBytes = checkpointBytes,
                legacyReadMilliseconds = legacyRead.TotalMilliseconds,
                sharedReadMilliseconds = sharedRead.TotalMilliseconds
            }
        };
    }

    private static CodexActivityTokenTotals? Sum(IEnumerable<CodexActivityComparisonDay> days)
    {
        var totals = days.Select(day => day.Breakdown).OfType<CodexActivityTokenTotals>().ToArray();
        return totals.Length == 0 ? null : totals.Aggregate(CodexActivityTokenTotals.Zero, (sum, day) => sum + day);
    }

    private static object Tokens(CodexActivityTokenTotals? legacy, CodexActivityTokenTotals? shared) => new
    {
        legacy, shared,
        delta = legacy is null || shared is null ? null :
            new CodexActivityTokenTotals(shared.InputTokens - legacy.InputTokens, shared.OutputTokens - legacy.OutputTokens,
                shared.CachedInputTokens - legacy.CachedInputTokens, shared.ReasoningOutputTokens - legacy.ReasoningOutputTokens)
    };

    private static object Projects(IEnumerable<CodexActivityDimension> legacy, IEnumerable<CodexActivityDimension> shared)
    {
        var older = legacy.ToDictionary(row => row.Name, StringComparer.OrdinalIgnoreCase);
        var newer = shared.ToDictionary(row => row.Name, StringComparer.OrdinalIgnoreCase);
        return older.Keys.Concat(newer.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).Select(name => new
        {
            name,
            legacy = older.GetValueOrDefault(name),
            shared = newer.GetValueOrDefault(name)
        }).ToArray();
    }
}
