using System.Globalization;
using System.Text.Json;
using HomeOps.Api.Acquisition;
using HomeOps.Api.Data;
using HomeOps.Api.Operations.Git;
using HomeOps.Api.Operations.Telemetry.Codex;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.History.Baselines;

internal static class BaselineEndpoints
{
    internal const string Route = "/api/context/environmental-baselines/v1";
    private static readonly JsonSerializerOptions Readable = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static void MapBaselines(this WebApplication app, int port)
    {
        var group = app.MapGroup(Route).ExcludeFromDescription();
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return CodexMonitorEndpoints.RequestAllowed(http, port)
                ? await next(context) : Results.StatusCode(403);
        });

        group.MapGet("", async (HttpRequest request, BaselineService service, TimeProvider clock, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            if (!TryQuery(request.Query, now, out var asOf, out var source))
                return Results.BadRequest(new { error = "Use an optional asOf with UTC offset through now and source=all, weather, codex, git or wakatime." });
            var report = await service.ReadAsync(source, asOf, now, ct);
            return report is null ? Results.StatusCode(503) : Results.Json(report, Readable);
        });

        group.MapGet("/evidence/{key}", (string key, HttpRequest request, BaselineService service) =>
            request.Query.Count != 0 ? Results.BadRequest() :
            service.Find(key) is { } evidence ? Results.Json(evidence, Readable) : Results.NotFound());
    }

    internal static bool TryQuery(IQueryCollection query, DateTimeOffset now, out DateTimeOffset? asOf, out string source)
    {
        asOf = null;
        source = query.TryGetValue("source", out var selected) ? selected.ToString() : "all";
        if (source is not ("all" or "weather" or "codex" or "git" or "wakatime") ||
            query.Any(p => p.Value.Count != 1 || p.Key is not ("source" or "asOf"))) return false;
        if (!query.TryGetValue("asOf", out var value)) return true;
        var text = value.ToString();
        if (!(text.EndsWith('Z') || text.Length > 6 && text[^6] is '+' or '-') ||
            !DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsed) ||
            parsed < DateTimeOffset.UnixEpoch || parsed > now) return false;
        asOf = parsed;
        return true;
    }
}

internal sealed record Report(int SchemaVersion, DateTimeOffset AsOf, DateTimeOffset GeneratedAt, string Zone, Item[] Items);

internal sealed class BaselineService(IServiceProvider services, TimeProvider clock, IOptions<SmhiWeatherOptions> weather,
    GitBaselineReader git, WakaBaselineReader waka, ILogger<BaselineService> logger) : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly SemaphoreSlim gate = new(1);

    internal Manifest? Find(string key) => key.Length == 64 ? cache.Get<Manifest>(key) : null;

    internal async Task<Report?> ReadAsync(string source, DateTimeOffset? requested, DateTimeOffset now, CancellationToken ct)
    {
        // Explicit replays bypass the response cache. Git and WakaTime retain their own source TTLs.
        if (requested is null && cache.Get<Report>(source) is { } hit) return hit;
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(3), ct)) return null;
        try
        {
            if (requested is null && cache.Get<Report>(source) is { } ready) return ready;
            // Reserve room for a whole report, including each evidence key, before publishing it.
            if (cache.Count > 230) cache.Compact(.25);
            var asOf = requested ?? now;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var token = timeout.Token;
            var items = new List<Item>();
            foreach (var name in source == "all" ? new[] { "weather", "codex", "git", "wakatime" } : [source])
            {
                Input[] inputs;
                try
                {
                    inputs = await ReadSource(name, asOf, now, token);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    logger.LogWarning("Baseline source {Source} unavailable ({Failure})", name, ex.GetType().Name);
                    inputs = Missing(name);
                }

                foreach (var input in inputs)
                {
                    var (item, manifest) = BaselineProjection.Project(input, asOf);
                    cache.Set(item.Evidence, manifest, new MemoryCacheEntryOptions()
                        .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
                    items.Add(item);
                }
            }

            var result = new Report(1, asOf, clock.GetUtcNow(), BaselineProjection.Zone, items.ToArray());
            if (requested is null)
                cache.Set(source, result, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(15)));
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Input[]> ReadSource(string name, DateTimeOffset asOf, DateTimeOffset now, CancellationToken ct)
    {
        if (name == "weather")
        {
            await using var scope = services.CreateAsyncScope();
            return await WeatherBaselines.ReadAsync(scope.ServiceProvider.GetRequiredService<HomeOpsDbContext>(),
                weather.Value, asOf, ct);
        }

        return name switch
        {
            "codex" when services.GetRequiredService<IOptions<CodexAnalyticsOptions>>().Value.Enabled &&
                services.GetService<CodexAnalyticsStore>() is { } store =>
                DigitalBaselines.Calculate(UsageReader.Load(store, asOf, now, ct), asOf),
            "git" => DigitalBaselines.Git(await git.LoadAsync(asOf, now, ct), asOf),
            "wakatime" => DigitalBaselines.WakaTime(await waka.LoadAsync(asOf, now, ct), asOf),
            _ => Missing(name)
        };
    }

    private static Input[] Missing(string name)
    {
        var snapshot = new UsageSnapshot(null, null, "", ["sourceUnavailable"], (_, _) => new(0, 0, "sourceUnavailable"));
        return name switch
        {
            "weather" => WeatherBaselines.Missing(),
            "git" => DigitalBaselines.Git(snapshot, default),
            "wakatime" => DigitalBaselines.WakaTime(snapshot, default),
            _ => DigitalBaselines.Calculate(snapshot, default)
        };
    }

    public void Dispose()
    {
        cache.Dispose();
        gate.Dispose();
    }
}
