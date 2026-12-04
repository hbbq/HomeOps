using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexMonitorCollector(
    ICodexDaemonReader daemonReader, ICodexSqliteReader sqliteReader, ICodexRolloutReader rolloutReader,
    CodexSessionTitleIndex titleIndex,
    IOptionsMonitor<CodexMonitorOptions> settings, IHostEnvironment environment, TimeProvider clock,
    ILogger<CodexMonitorCollector> logger) : BackgroundService, ICodexDeveloperSummarySource
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan StatusLifetime = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SqliteInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SourceLifetime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BudgetBackoff = TimeSpan.FromSeconds(2);
    private CodexMonitorOptions Options => settings.CurrentValue;
    private Published? snapshot;
    private CodexThreadRecord[] records = [];
    private HashSet<string> metadataLookup = new(StringComparer.Ordinal);
    private CodexDaemonBatch daemon = new([], false);
    private CodexSqliteBatch sqlite = new([], false);
    private CodexRolloutBatch rollouts = new([], false);
    private DateTimeOffset? daemonAt, sqliteAt, rolloutAt;
    private DateTimeOffset nextSqlite, nextDaemon;
    private bool daemonConnected;
    private int daemonFailures;
    private string? home;
    private CodexMonitorProjects? projects;
    private CodexMonitorLimits? limits;
    private ulong revision;
    private readonly string generation = Guid.NewGuid().ToString("N")[..12];

    internal CodexLiveSnapshot? Snapshot => Volatile.Read(ref snapshot)?.Live;
    internal CodexCompactSnapshot? CompactSnapshot => Volatile.Read(ref snapshot)?.Compact;
    internal CodexMonitorSummary? Summary => Snapshot?.Summary;

    public CodexDeveloperSummary ReadDeveloperSummary(DateTimeOffset now) =>
        Volatile.Read(ref snapshot)?.Developer.At(now) ?? CodexDeveloperSummary.Unknown;

    private sealed record Published(CodexLiveSnapshot Live, CodexCompactSnapshot Compact, CodexDeveloperSummary Developer);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!Options.Enabled) return;
        try
        {
            home = ResolveHome(Options.CodexHome);
            var workspace = Path.GetFullPath(Options.WorkspacePath, environment.ContentRootPath);
            projects = new(workspace, Path.GetFullPath(Options.WorktreesPath, environment.ContentRootPath));
            if (home is not null) limits = new(home, workspace);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning("Codex monitor paths are unavailable.");
        }

        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            do
            {
                try
                {
                    await CollectAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Codex paths, RPC errors, and malformed records may contain session content.
                    logger.LogWarning("Codex monitor did not complete a collection cycle.");
                    Publish(clock.GetUtcNow(), [], [], []);
                    await Task.Delay(BudgetBackoff, clock, stoppingToken);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CollectAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (home is null)
        {
            var unavailable = new CodexSourceHealth("appServer", "unavailable", null, "codexHomeMissing");
            Publish(now, [], [], [unavailable, unavailable with { Source = "sqlite" }, unavailable with { Source = "jsonl" }]);
            return;
        }

        if (now >= nextDaemon)
        {
            var known = records.Where(row => row.ParentId is null && row.Turn?.Outcome == "inProgress")
                .Take(16).Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            var read = await daemonReader.ReadAsync(home, known, token);
            now = clock.GetUtcNow();
            daemonConnected = read.Error is null || read.Threads.Count > 0;
            if (daemonConnected)
            {
                daemon = read;
                daemonAt = now;
                daemonFailures = 0;
                nextDaemon = now;
            }
            else
            {
                daemon = daemon with { Error = read.Error, Complete = false };
                daemonFailures = Math.Min(4, daemonFailures + 1);
                nextDaemon = now.AddSeconds(Math.Min(30, 2 << daemonFailures));
            }
        }

        var runtimeFresh = Fresh(daemonAt, now, StatusLifetime);
        var loaded = (runtimeFresh ? daemon.Threads : [])
            .Where(item => item.Value.Status is "active" or "idle" or "systemError")
            .Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        // A newly discovered daemon thread can bypass the slower metadata timer.
        if (now >= nextSqlite || loaded.Any(id => !metadataLookup.Contains(id)))
        {
            var read = sqliteReader.Read(home, now.AddHours(-RecentHours), loaded, token);
            metadataLookup = loaded;
            if (read.Error is null || read.Threads.Count > 0)
            {
                sqlite = read;
                records = read.Threads.ToArray();
                sqliteAt = clock.GetUtcNow();
            }
            else sqlite = sqlite with { Complete = false, Error = read.Error };
            nextSqlite = now + SqliteInterval;
        }

        var relevant = records.Where(row => loaded.Contains(row.Id) || row.Turn?.Outcome == "inProgress")
            .Concat(records).DistinctBy(row => row.Id).ToArray();
        var parsed = rolloutReader.Read(home, relevant, Options.IncludeTaskText, token);
        if (parsed.Error is null || parsed.Threads.Count > 0)
        {
            rollouts = parsed;
            rolloutAt = clock.GetUtcNow();
        }
        else rollouts = rollouts with { Complete = false, Error = parsed.Error };

        now = clock.GetUtcNow();
        limits?.BeginCycle(now);
        projects?.BeginCycle(now);
        var titles = titleIndex.Read(home, records.Select(row => row.Id).Concat(loaded).ToHashSet(StringComparer.OrdinalIgnoreCase), now, token);
        var compactSessions = new List<CodexCompactSession>();
        var threads = CodexMonitorProjection.Build(records, daemon, daemonAt, runtimeFresh, rollouts, sqliteAt,
            Fresh(sqliteAt, now, SourceLifetime), Fresh(rolloutAt, now, SourceLifetime), Options.IncludeTaskText, projects,
            limits, now, RecentHours, titles, sqlite.Complete, compactSessions);
        Publish(now, threads, compactSessions.ToArray(),
        [
            Source("appServer", daemonAt, runtimeFresh, daemonConnected, daemon.Complete, daemon.Error),
            Source("sqlite", sqliteAt, Fresh(sqliteAt, now, SourceLifetime), sqlite.Error is null, sqlite.Complete && sqlite.TurnHistoryAvailable,
                sqlite.Error ?? (sqlite.TurnHistoryAvailable ? null : "turnHistoryUnavailable")),
            Source("jsonl", rolloutAt, Fresh(rolloutAt, now, SourceLifetime), rollouts.Error is null, rollouts.Complete, rollouts.Error)
        ]);
    }

    private int RecentHours => Math.Clamp(Options.RecentHours, 1, 168);

    private void Publish(DateTimeOffset now, CodexLiveThread[] threads, CodexCompactSession[] compactSessions, CodexSourceHealth[] sources)
    {
        var roots = threads.Where(thread => thread.ParentId is null).Select(thread => thread.Id).ToArray();
        var runtime = sources.Any(source => source.Source == "appServer" && source.State == "healthy");
        var metadata = sources.Any(source => source.Source == "sqlite" && source.State == "healthy");
        var log = sources.Any(source => source.Source == "jsonl" && source.State == "healthy");
        // Even a complete list from one daemon cannot prove host-wide coverage.
        var coverage = runtime && metadata && log ? "observedScope" :
            sources.Any(source => source.ObservedAt.HasValue) ? "partial" : "unknown";
        var counts = CodexSummaryCounts.Count(threads);
        var summary = new CodexMonitorSummary(
            counts.ActiveSessions,
            threads.Count(thread => thread.Relation == "subagent" && thread.Activity.Value == "running"),
            threads.Count(thread => thread.Relation == "subagent" && CodexMonitorProjection.IsWaiting(thread.Activity.Value)),
            coverage);
        var developer = counts.ForDeveloper(sources.FirstOrDefault(source => source.Source == "appServer"),
            daemonConnected, metadata);
        var live = new CodexLiveSnapshot(1, $"{generation}-{++revision}", now, RecentHours, Options.IncludeTaskText,
            new CodexMonitorCoverage(coverage, "configuredLocalHomeAndDaemon", runtime, metadata, log), sources, summary, roots, threads);
        Volatile.Write(ref snapshot, new Published(live, new(now, sources, compactSessions), developer));
    }

    private static bool Fresh(DateTimeOffset? at, DateTimeOffset now, TimeSpan lifetime) => at.HasValue && now - at.Value < lifetime;

    private static CodexSourceHealth Source(string source, DateTimeOffset? at, bool fresh, bool available, bool complete, string? reason) =>
        new(source, !at.HasValue ? "unavailable" : !fresh ? "stale" : !available || !complete ? "partial" : "healthy", at, reason);

    private static string? ResolveHome(string configured)
    {
        var home = string.IsNullOrWhiteSpace(configured) ? Environment.GetEnvironmentVariable("CODEX_HOME") : configured;
        if (string.IsNullOrWhiteSpace(home))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(profile)) return null;
            home = Path.Combine(profile, ".codex");
        }
        if (!Path.IsPathFullyQualified(home) || home.StartsWith(@"\", StringComparison.Ordinal)) return null;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
    }
}
