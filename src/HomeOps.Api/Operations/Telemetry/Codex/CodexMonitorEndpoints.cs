using System.Net;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal static class CodexMonitorEndpoints
{
    internal const string Page = "/operations/codex-agent-monitor";
    internal const string CompactPage = Page + "/compact";
    internal const string Api = "/api/codex-telemetry/v1";
    private const string Assets = "HomeOps.CodexMonitor.";

    internal static void AddCodexMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CodexMonitorOptions>().Bind(configuration.GetSection(CodexMonitorOptions.Section));
        services.AddSingleton<ICodexDaemonReader, CodexDaemonReader>();
        services.AddSingleton<ICodexSqliteReader, CodexSqliteReader>();
        services.AddSingleton<ICodexRolloutReader, CodexRolloutReader>();
        services.AddSingleton<CodexSessionTitleIndex>();
        services.AddSingleton<CodexMonitorCollector>();
        services.AddSingleton<ICodexDeveloperSummarySource>(provider => provider.GetRequiredService<CodexMonitorCollector>());
        services.AddHostedService(provider => provider.GetRequiredService<CodexMonitorCollector>());
    }

    internal static void ProtectCodexMonitor(this WebApplication app, int port)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(Page) ||
                context.Request.Path.StartsWithSegments(CodexAnalyticsEndpoints.Page) ||
                context.Request.Path.StartsWithSegments("/api/codex-telemetry"))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; " +
                    "base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                if (!RequestAllowed(context, port))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(context);
        });
    }

    internal static bool RequestAllowed(HttpContext context, int port)
    {
        if (port is < 1 or > 65535 || !context.Request.IsHttps || context.Connection.LocalPort != port ||
            context.Request.Host.Port != port || !Loopback(context.Connection.LocalIpAddress) ||
            !OperationsCenterExtensions.IsDirectLocalRequest(context))
            return false;

        var headers = context.Request.Headers;
        if (headers.Keys.Any(key => key.Equals("Via", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CF-", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (headers.TryGetValue("Sec-Fetch-Site", out var site) && site.ToString() is not ("none" or "same-origin") &&
            !UserOpenedPage(context))
            return false;

        return !headers.TryGetValue("Origin", out var origin) ||
            string.Equals(origin.ToString(), $"https://{context.Request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    internal static void MapCodexMonitor(this WebApplication app)
    {
        app.MapGet(Page, () => Asset("index.html", "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/styles.css", () => Asset("styles.css", "text/css; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(Page + "/app.js", () => Asset("app.js", "text/javascript; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(CompactPage, () => Asset("compact.html", "text/html; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(CompactPage + "/styles.css", () => Asset("compact.css", "text/css; charset=utf-8")).ExcludeFromDescription();
        app.MapGet(CompactPage + "/app.js", () => Asset("compact.js", "text/javascript; charset=utf-8")).ExcludeFromDescription();

        var api = app.MapGroup(Api).ExcludeFromDescription();
        api.MapGet("/live", (CodexMonitorCollector collector) => ReadOverview(collector.Snapshot));
        api.MapGet("/compact", (CodexMonitorCollector collector) => ReadCompact(collector.CompactSnapshot));
        api.MapGet("/threads/{id}", (string id, CodexMonitorCollector collector,
            IOptionsMonitor<CodexMonitorOptions> options, TimeProvider clock) =>
            ReadThread(collector.Snapshot, id, options.CurrentValue.IncludeTaskText, clock.GetUtcNow()));
    }

    internal static IResult ReadCompact(CodexCompactSnapshot? snapshot) => snapshot is null
        ? TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable)
        : TypedResults.Ok(snapshot);

    internal static IResult ReadOverview(CodexLiveSnapshot? snapshot)
    {
        if (snapshot is null) return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        var threads = snapshot.Threads.Select(row => row.Tasks.Length == 0 ? row : row with { Tasks = [] }).ToArray();
        return TypedResults.Ok(snapshot with { Threads = threads });
    }

    internal static IResult ReadThread(CodexLiveSnapshot? snapshot, string id, bool includeTaskText, DateTimeOffset now)
    {
        if (snapshot is null) return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (id.Length != 24 || !id.All(char.IsAsciiHexDigit)) return TypedResults.NotFound();
        return snapshot.Threads.FirstOrDefault(row => string.Equals(row.Id, id, StringComparison.Ordinal)) is { } thread
            ? TypedResults.Ok(thread with
            {
                Tasks = thread.Tasks.Select(task => includeTaskText && now - task.At < TimeSpan.FromHours(24)
                    ? task : task with { Text = null }).ToArray()
            })
            : TypedResults.NotFound();
    }

    private static IResult Asset(string name, string contentType) =>
        typeof(CodexMonitorEndpoints).Assembly.GetManifestResourceStream(Assets + name) is { } stream
            ? TypedResults.File(stream, contentType)
            : TypedResults.NotFound();

    // The static shell can be opened through a user-clicked link. Its data still requires a same-origin GET.
    private static bool UserOpenedPage(HttpContext context) =>
        (string.Equals(context.Request.Path.Value?.TrimEnd('/'), Page, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(context.Request.Path.Value?.TrimEnd('/'), CompactPage, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(context.Request.Path.Value?.TrimEnd('/'), CodexAnalyticsEndpoints.Page, StringComparison.OrdinalIgnoreCase)) &&
        context.Request.Headers["Sec-Fetch-Mode"] == "navigate" &&
        context.Request.Headers["Sec-Fetch-Dest"] == "document" &&
        context.Request.Headers["Sec-Fetch-User"] == "?1";

    private static bool Loopback(IPAddress? address) => address is not null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}
