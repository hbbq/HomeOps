using HomeOps.Api.Operations.Telemetry.Codex;

namespace HomeOps.Api.Operations;

internal sealed record MobilePost(string Kind, string Id, string Source, string Title, string Body,
    DateTimeOffset Timestamp, DateTimeOffset? FreshUntil = null, int? Progress = null, DateTimeOffset? Eta = null)
{
    internal string Preference => Id switch
    {
        "codex:awaiting-input" => "CodexInput",
        "snapmaker:u1" => "PrintActive",
        "roborock:s5" => "CleaningActive",
        _ when Id.StartsWith("snapmaker:", StringComparison.Ordinal) => "PrintCompleted",
        _ when Id.StartsWith("roborock:", StringComparison.Ordinal) => "CleaningCompleted",
        _ when Id.StartsWith(MobileSmartThings.IdPrefix, StringComparison.Ordinal) => "SmartThingsHealth",
        _ => "QuotaReset"
    };
}

internal sealed class MobilePublisher(OperationsCollector collector, IHttpClientFactory clients,
    IConfiguration config, TimeProvider clock, ILogger<MobilePublisher> logger) : BackgroundService
{
    private readonly MobileDevices devices = new();
    private readonly MobileQuotas quotas = new();
    private readonly MobileSmartThings smartThings = new();
    private readonly Dictionary<string, MobilePost> pending = new();
    private DateTimeOffset? codexObserved;
    private bool? waiting;
    private bool unavailable;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), clock);
        using var http = clients.CreateClient("BqMobile");
        do
        {
            try
            {
                var now = clock.GetUtcNow();
                ObserveCodex(collector.DeveloperCodexSummary(now), now);
                foreach (var (key, sample, staleAfter, events) in collector.MobileReadings(now))
                {
                    var updates = key is "codexCapacity" or ClaudeCapacitySource.SourceKey
                        ? quotas.Observe(key, sample, now, staleAfter, events)
                        : devices.Observe(key, sample, now, staleAfter);
                    foreach (var post in updates) Queue(post);
                }
                foreach (var post in smartThings.Observe(collector.MobileSmartThingsReadings(now))) Queue(post);
                await DeliverAsync(http, now, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                // Publication is optional. Never fail a collector or block its publication lock.
                if (!unavailable) logger.LogWarning("BQ Mobile sync unavailable ({Failure})", error.GetType().Name);
                unavailable = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal void Queue(MobilePost post) => pending[post.Id] = post;

    internal void ObserveCodex(CodexDeveloperSummary sample, DateTimeOffset now)
    {
        if (sample is not { ObservedAt: { } at, FreshUntil: { } until, InputSessions: { } count,
                Coverage: "partial" or "observedScope" } ||
            at > now || until <= now || at <= codexObserved || count < 0 ||
            count == 0 && sample.Coverage != "observedScope") return;
        codexObserved = at;
        if (count == 0 && waiting == false) return;
        waiting = count > 0;
        var body = count == 1 ? "One session needs input or approval." : $"{count} sessions need input or approval.";
        Queue(new(count == 0 ? "resolve" : "condition", "codex:awaiting-input", "Codex",
            "Codex awaiting input", body, at, until));
    }

    internal async Task DeliverAsync(HttpClient http, DateTimeOffset now, CancellationToken token)
    {
        // Retain only the newest state per live ID and a short window of undelivered events.
        foreach (var post in pending.Values.ToArray())
        {
            if ((post.Kind == "condition" && post.FreshUntil <= now) ||
                (post.Kind == "event" && post.Timestamp < now.AddHours(-1)))
            {
                pending.Remove(post.Id);
            }
        }
        foreach (var post in pending.Values.ToArray())
        {
            var preference = post.Preference;
            using var response = await http.PostAsJsonAsync(post.Kind, new
            {
                post.Id, post.Source, post.Title, post.Body, post.Timestamp, post.FreshUntil, post.Progress, post.Eta,
                priority = preference is "CodexInput" or "SmartThingsHealth" ? "attention" : "normal",
                push = config.GetValue<bool>($"Operations:Mobile:Push:{preference}")
            }, token);
            if (!response.IsSuccessStatusCode && (int)response.StatusCode is >= 400 and < 500 and not 429)
                logger.LogWarning("BQ Mobile rejected {Preference} ({Status})", preference, (int)response.StatusCode);
            else
                response.EnsureSuccessStatusCode();
            pending.Remove(post.Id);
            if (unavailable) logger.LogInformation("BQ Mobile sync restored");
            unavailable = false;
        }
    }
}
