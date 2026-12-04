using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal static class CodexAnalyticsEndpoints
{
    internal const string Page = "/operations/codex-analytics";
    internal const string Api = CodexMonitorEndpoints.Api + "/analytics";

    internal static void AddCodexAnalytics(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddCodexHistory(configuration);
        CodexQuotaImporter.AddCodexQuota(services);
    }

    internal static void AddCodexHistory(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CodexAnalyticsOptions>().Bind(configuration.GetSection(CodexAnalyticsOptions.Section));
        services.AddSingleton<CodexAnalyticsStore>();
        services.AddSingleton<CodexActivityHistoryAdapter>();
        services.AddHostedService<CodexAnalyticsImporter>();
    }

    internal static void MapCodexAnalytics(this WebApplication app)
    {
        app.MapGet(Page + "/", () => Asset("index.html", "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/styles.css", () => Asset("styles.css", "text/css; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/app.js", () => Asset("app.js", "text/javascript; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/capacity.js", () => Asset("capacity.js", "text/javascript; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/activity.js", () => Asset("activity.js", "text/javascript; charset=utf-8")).ExcludeFromDescription();
        var api = app.MapGroup(Api).ExcludeFromDescription();

        api.MapGet("/coverage", (CodexAnalyticsStore store) => Available(() => Results.Ok(new
        {
            schemaVersion = 1, import = store.GetStatus()
        })));
        api.MapGet("/activity", (HttpRequest request, CodexAnalyticsStore store, TimeProvider clock) =>
        {
            if (!CodexAnalyticsQueries.TrySelection(request.Query, clock.GetUtcNow(), out var selection)) return InvalidQuery();
            var filters = ActivityFilters(selection);
            return Available(() =>
            {
                using var connection = store.OpenRead();
                using var snapshot = connection.BeginTransaction(deferred: true);
                CodexAgentActivityReport Period(CodexAnalyticsRange range) => CodexAgentActivityAnalysis.Analyze(
                    CodexAgentActivityData.Read(store, connection, snapshot, range, filters), range, filters, connection, snapshot);
                var primary = Period(selection.Range);
                var comparison = selection.Compare is { } other ? Period(other) : null;
                return Results.Ok(new { schemaVersion = 1, primary, comparison });
            });
        });
        api.MapGet("/activity/timeline", (HttpRequest request, CodexAnalyticsStore store, TimeProvider clock) =>
        {
            var rootId = request.Query["root"].ToString();
            if (!CodexAnalyticsQueries.IsPublicId(rootId) ||
                !CodexAnalyticsQueries.TrySelection(request.Query, clock.GetUtcNow(), out var selection)) return InvalidQuery();
            var offset = 0;
            var limit = 30;
            if (request.Query.TryGetValue("offset", out var requestedOffset) &&
                (!int.TryParse(requestedOffset, out offset) || offset is < 0 or > 20_000)) return InvalidQuery();
            if (request.Query.TryGetValue("limit", out var requestedLimit) &&
                (!int.TryParse(requestedLimit, out limit) || limit is < 1 or > 50)) return InvalidQuery();
            return Available(() =>
            {
                using var connection = store.OpenRead();
                using var snapshot = connection.BeginTransaction(deferred: true);
                var range = selection.Range;
                var filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["root"] = rootId };
                var data = CodexAgentActivityData.Read(store, connection, snapshot, range, filters, rootId);
                var root = data.Threads.FirstOrDefault(thread => thread.Id == rootId && thread.RootId == rootId);
                if (root is null) return Results.NotFound();
                var (tracks, totalTracks) = CodexAgentActivityAnalysis.Timeline(data, range, rootId, offset, limit);
                int? nextOffset = offset + tracks.Length < totalTracks ? offset + tracks.Length : null;
                return Results.Ok(new { schemaVersion = 1, range, data.Coverage, root, tracks, nextOffset, totalTracks });
            });
        });
        api.MapPost("/import", (HttpContext context, CodexAnalyticsImportControl control, CodexAnalyticsStore store) =>
            context.Request.Headers["X-HomeOps-Codex-Analytics"] != "1" ? Results.StatusCode(403) :
            Available(() =>
            {
                store.SetPaused(control.Paused);
                return Results.Ok(new { schemaVersion = 1, import = store.GetStatus() });
            }));
        api.MapGet("/filters", (CodexAnalyticsStore store) => Available(() =>
        {
            using var connection = store.OpenRead();
            return Results.Ok(new { schemaVersion = 1, values = CodexAnalyticsQueries.ReadOptions(connection) });
        }));
        api.MapGet("/usage", (HttpRequest request, CodexAnalyticsStore store, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow();
            if (!CodexAnalyticsQueries.TrySelection(request.Query, now, out var selection)) return InvalidQuery();
            return Available(() =>
            {
                using var connection = store.OpenRead();
                // Use one WAL snapshot for both sides of the comparison. Queries are read-only.
                using var snapshot = connection.BeginTransaction(deferred: true);
                var bucket = CodexAnalyticsQueries.EffectiveBucket(selection, now);
                var primary = CodexAnalyticsQueries.ReadUsage(store, connection, selection, selection.Range, bucket, snapshot);
                var comparison = selection.Compare is { } other
                    ? CodexAnalyticsQueries.ReadUsage(store, connection, selection, other, bucket, snapshot) : null;
                return Results.Ok(new { schemaVersion = 1, selection.Metric, primary, comparison, rateCard = CodexCreditRateCard.Info });
            });
        });
        api.MapGet("/capacity", (HttpRequest request, CodexQuotaStore quota, CodexAnalyticsStore usage, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow();
            if (!CodexAnalyticsQueries.TrySelection(request.Query, now, out var selection)) return InvalidQuery();
            return Available(() =>
            {
                var range = selection.Range;
                var history = quota.Read(range.From, range.To);
                var sources = new[] { "appServer", "agentController" }.Select(source =>
                {
                    var times = history.Points.Where(point => point.Source == source &&
                        point.Timestamp >= range.From && point.Timestamp < range.To).Select(point => point.Timestamp).Distinct().ToArray();
                    return new
                    {
                        source, state = times.Length == 0 ? "unknown" : "observed", samples = times.Length,
                        earliestAt = times.Length == 0 ? (DateTimeOffset?)null : times.Min(),
                        latestAt = times.Length == 0 ? (DateTimeOffset?)null : times.Max()
                    };
                });
                return Results.Ok(new
                {
                    schemaVersion = 1, range,
                    coverage = new { scope = "configuredAccountSources", history.Coverage.Status, history.Coverage.Reasons, sources },
                    entitlements = CodexQuotaAnalysis.Entitlements(history, range),
                    windows = CodexQuotaAnalysis.Analyze(history, range, now, usage)
                });
            });
        });
        api.MapGet("/sessions", (HttpRequest request, CodexAnalyticsStore store, TimeProvider clock) =>
        {
            if (!CodexAnalyticsQueries.TrySelection(request.Query, clock.GetUtcNow(), out var selection)) return InvalidQuery();
            var limit = 50;
            if (request.Query.TryGetValue("limit", out var requested) &&
                (!int.TryParse(requested, out limit) || limit is < 1 or > 100)) return InvalidQuery();
            return Available(() =>
            {
                using var connection = store.OpenRead();
                try
                {
                    var (rows, nextCursor) = CodexAnalyticsQueries.ReadSessions(connection, selection, limit, request.Query["cursor"]);
                    return Results.Ok(new { schemaVersion = 1, rows, nextCursor });
                }
                catch (ArgumentException)
                {
                    return InvalidQuery();
                }
            });
        });
        api.MapGet("/sessions/{id}", (string id, HttpRequest request, CodexAnalyticsStore store,
            TimeProvider clock, IServiceProvider services) =>
        {
            if (!CodexAnalyticsQueries.IsPublicId(id)) return Results.NotFound();
            var now = clock.GetUtcNow();
            if (!CodexAnalyticsQueries.TrySelection(request.Query, now, out var selection)) return InvalidQuery();
            selection = selection with { Filters = new Dictionary<string, string>(selection.Filters) { ["session"] = id } };
            return Available(() =>
            {
                using var connection = store.OpenRead();
                using var snapshot = connection.BeginTransaction(deferred: true);
                var (rows, _) = CodexAnalyticsQueries.ReadSessions(connection, selection, 1, null, snapshot);
                if (rows.Count == 0) return Results.NotFound();
                var monitor = services.GetService<CodexMonitorCollector>();
                var monitorUrl = monitor?.Snapshot?.Threads.Any(thread => thread.Id == id) == true
                    ? CodexMonitorEndpoints.Page + "?thread=" + id : null;
                var usage = CodexAnalyticsQueries.ReadUsage(store, connection, selection, selection.Range,
                    CodexAnalyticsQueries.EffectiveBucket(selection, now), snapshot);
                return Results.Ok(new { schemaVersion = 1, session = rows[0], usage, monitorUrl });
            });
        });
    }

    private static IResult InvalidQuery() => Results.BadRequest(new { error = "invalidAnalyticsQuery" });

    private static IReadOnlyDictionary<string, string> ActivityFilters(CodexAnalyticsSelection selection) =>
        selection.Filters.Where(pair => pair.Key != "speed").ToDictionary(StringComparer.Ordinal);

    private static IResult Available(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { error = "analyticsUnavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult Asset(string name, string contentType) =>
        typeof(CodexAnalyticsEndpoints).Assembly.GetManifestResourceStream("HomeOps.CodexAnalytics." + name) is { } stream
            ? Results.File(stream, contentType) : Results.NotFound();

    private sealed record CodexAnalyticsImportControl(bool Paused);
}
