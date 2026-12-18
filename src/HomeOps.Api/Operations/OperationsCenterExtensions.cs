using System.Net;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal static class OperationsCenterExtensions
{
    public static void AddOperationsCenter(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OperationsOptions>(configuration.GetSection("Operations"));
        services.AddHttpClient("OperationsOddmint", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            });
        AddTelemetryClient(services, "OperationsOpenAi");
        AddTelemetryClient(services, "OperationsWakaTime");
        AddTelemetryClient(services, "OperationsGitHub");
        AddTelemetryClient(services, U1OperationsSource.ClientName);
        services.AddSingleton<IU1Estimator, U1FullJobEstimator>();
        services.AddSingleton<U1ThumbnailCache>();
        services.AddSingleton<U1PrintPreviews>();
        if (configuration.GetValue("Operations:SnapmakerU1:Enabled", false))
            services.AddSingleton<IOperationsSource, U1OperationsSource>();
        services.AddSingleton<RoborockMapCache>();
        if (configuration.GetValue("Operations:RoborockS5:Enabled", false))
            services.AddSingleton<IOperationsSource, RoborockOperationsSource>();
        services.AddSingleton<LocalGitOperationsSource>();
        services.AddSingleton<IOperationsSource>(provider => provider.GetRequiredService<LocalGitOperationsSource>());
        services.AddSingleton<GitHubOperationsSource>();
        services.AddSingleton<IOperationsSource>(provider => provider.GetRequiredService<GitHubOperationsSource>());
        services.AddSingleton<IOperationsSource, GitComparisonSource>();
        services.AddSingleton<ICodexAppServer, CodexAppServerClient>();
        services.AddSingleton<IOperationsSource, CodexCapacitySource>();
        services.AddSingleton<IOperationsSource, CodexActivitySource>();
        services.AddSingleton<IClaudeCapacityClient, ClaudeCapacityClient>();
        services.AddSingleton<IOperationsSource, ClaudeCapacitySource>();
        services.AddSingleton<IOperationsSource, OpenAiUsageSource>();
        services.AddSingleton<IOperationsSource, WakaTimeSource>();
        services.AddSingleton<OperationsActivity>();
        services.AddSingleton<AttentionEngine>();
        services.AddSingleton<IOperationsSource, HomeOperationsSource>();
        services.AddSingleton<IOperationsSource, AcquisitionOperationsSource>();
        services.AddSingleton<IOperationsSource, AgentControllerHistorySource>();
        services.AddSingleton<IOperationsSource, WeatherOperationsSource>();
        services.AddSingleton<IOperationsSource, ForecastOperationsSource>();
        services.AddSingleton<IOperationsSource, AgentControllerOperationsSource>();
        services.AddSingleton<IOperationsSource, OddmintOperationsSource>();
        services.AddSingleton<IOperationsSource, OddmintBusinessSource>();
        services.AddHttpClient("OperationsBqReadiness", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            }).RemoveAllLoggers();
        services.AddSingleton<BqServicesOperationsSource>();
        services.AddSingleton<IOperationsSource>(provider => provider.GetRequiredService<BqServicesOperationsSource>());
        services.AddSingleton<IOperationsSource, ResidentOperationsSource>();
        services.AddSingleton<IOperationsSource, WindowsOperationsSource>();
        AddProbeClient(services, InternetOperationsSource.ClientName, 64 * 1024);
        AddProbeClient(services, SmhiWarningsOperationsSource.ClientName, 8 * 1024 * 1024);
        services.AddSingleton<IOperationsSource, InternetOperationsSource>();
        services.AddSingleton<IOperationsSource, SmhiWarningsOperationsSource>();
        services.AddSingleton<OperationsCollector>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<OperationsCollector>());
        if (configuration.GetValue<bool>("Operations:Mobile:Enabled"))
        {
            services.AddHttpClient("BqMobile", client =>
            {
                client.BaseAddress = new Uri("http://127.0.0.1:54136/local/");
                client.Timeout = TimeSpan.FromSeconds(2);
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseProxy = false, AllowAutoRedirect = false, UseCookies = false
            }).RemoveAllLoggers();
            services.AddHostedService<MobilePublisher>();
        }
    }

    private static void AddProbeClient(IServiceCollection services, string name, long maxResponseBytes)
    {
        services.AddHttpClient(name, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = maxResponseBytes;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            UseProxy = false
        }).RemoveAllLoggers();
    }

    private static void AddTelemetryClient(IServiceCollection services, string name)
    {
        services.AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
    }

    public static void MapOperationsCenter(this WebApplication app)
    {
        app.MapGet("/operations", (IWebHostEnvironment environment) =>
        {
            var page = environment.WebRootFileProvider.GetFileInfo("operations/index.html");
            return page.Exists ? Results.File(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
        }).ExcludeFromDescription();

        app.MapGet("/operations/hybrid", (IWebHostEnvironment environment) =>
        {
            var page = environment.WebRootFileProvider.GetFileInfo("operations/hybrid/index.html");
            return page.Exists ? Results.File(page.CreateReadStream(), "text/html; charset=utf-8") : Results.NotFound();
        }).ExcludeFromDescription();

        app.MapGet("/api/operations/claude-capacity", (HttpContext context, OperationsCollector collector) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!IsDirectLocalRequest(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return collector.ClaudeCapacitySnapshot() is { } snapshot ? Results.Ok(snapshot) : Results.NotFound();
        }).ExcludeFromDescription();

        app.MapGet("/api/operations", (HttpContext context, OperationsCollector collector,
            IOptions<OperationsOptions> options) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var address = context.Connection.RemoteIpAddress;
            if (!options.Value.AllowRemoteAccess && (address is null ||
                !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Ok(collector.Snapshot());
        }).WithName("GetOperationsCenter").WithTags("Operations Center")
          .WithSummary("Read the cached Operations Center display snapshot");
    }

    internal static bool IsDirectLocalRequest(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null || !IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address))
            return false;
        var host = context.Request.Host.Host.Trim('[', ']');
        return (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                IPAddress.TryParse(host, out var hostAddress) && IPAddress.IsLoopback(hostAddress)) &&
            !context.Request.Headers.Keys.Any(key => key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase));
    }
}
