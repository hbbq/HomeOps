using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexAnalyticsImporter(
    CodexAnalyticsStore store,
    IOptions<CodexAnalyticsOptions> settings,
    IOptions<CodexMonitorOptions> monitorOptions,
    IHostEnvironment environment,
    TimeProvider clock,
    ILogger<CodexAnalyticsImporter> logger,
    IServiceProvider services,
    IOptions<OperationsOptions>? operations = null) : BackgroundService
{
    private static readonly TimeSpan InventoryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(1);
    private const int SliceBytes = 1_048_576;
    private const int FileLimit = 20_000;
    private const int MaxDirectoryDepth = 16;


    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var activityOptions = operations?.Value.CodexActivity ?? new CodexActivityOptions();
        if (!settings.Value.Enabled && activityOptions.LocalMode == CodexActivityLocalMode.Legacy) return;
        var configured = string.IsNullOrWhiteSpace(settings.Value.CodexHome) ? monitorOptions.Value.CodexHome : settings.Value.CodexHome;
        var home = ResolveHome(configured);
        var workspace = Path.GetFullPath(monitorOptions.Value.WorkspacePath, environment.ContentRootPath);
        var worktrees = Path.GetFullPath(monitorOptions.Value.WorktreesPath, environment.ContentRootPath);
        var activityWorkspace = Path.GetFullPath(activityOptions.WorkspacePath, environment.ContentRootPath);
        var activityWorktrees = Path.GetFullPath(activityOptions.WorktreesPath, environment.ContentRootPath);
        var monitorHome = ResolveHome(monitorOptions.Value.CodexHome);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var projects = new CodexActivityProjects(workspace, worktrees);
        var activityProjects = string.Equals(workspace, activityWorkspace, comparison) &&
            string.Equals(worktrees, activityWorktrees, comparison) ? projects : new CodexActivityProjects(activityWorkspace, activityWorktrees);
        var observations = settings.Value.ObserveActivity && home is not null &&
            string.Equals(home, monitorHome, comparison) && services.GetService<CodexMonitorCollector>() is { } monitor
            ? new CodexAnalyticsActivityRecorder(store, monitor) : null;
        var bytesPerSecond = Math.Clamp(settings.Value.BytesPerSecond, CodexHistoryRollout.MinByteBudget, 32 * 1_048_576);
        IReadOnlyList<CodexAnalyticsFile> files = [];
        Dictionary<string, CodexAnalyticsCheckpoint> checkpoints = [];
        var nextInventory = DateTimeOffset.MinValue;
        var nextRetention = DateTimeOffset.MinValue;
        var batches = 0;
        var warned = false;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = clock.GetUtcNow();
                try
                {
                    if (now >= nextInventory)
                    {
                        nextInventory = now + InventoryInterval;
                        if (home is not null && CodexLocalPath.IsDirectory(home))
                        {
                            var inventory = Discover(home, now, stoppingToken);
                            store.UpdateInventory(home, inventory.Files, now, inventory.Complete, inventory.Reason);
                            files = inventory.Files;
                            checkpoints = store.ReadCheckpoints();
                        }
                        else
                        {
                            files = [];
                            store.ReportInventoryUnavailable(now, "codexHomeMissing");
                        }
                    }

                    observations?.Record(now);

                    if (now >= nextRetention)
                    {
                        store.Retain(now);
                        nextRetention = now.AddMinutes(2);
                    }

                    var file = home is null || store.IsPaused() ? null : NextFile(files, checkpoints, now, batches);
                    if (file is null)
                    {
                        await Task.Delay(IdleInterval, clock, stoppingToken);
                        continue;
                    }

                    checkpoints.TryGetValue(file.Key, out var saved);
                    var begin = Stopwatch.GetTimestamp();
                    try
                    {
                        var slice = CodexHistoryRollout.Read(home!, file.Path, saved?.Cursor, SliceBytes, stoppingToken,
                            captureActivity: true, activityProjects: activityProjects, activityAsOf: now);
                        var project = slice.Metadata is null ? null : projects.Location(CodexMonitorProjects.WorkingDirectory(slice.Metadata.Cwd));
                        if (store.Commit(file, slice, project, clock.GetUtcNow(), (long)Stopwatch.GetElapsedTime(begin).TotalMilliseconds))
                        {
                            checkpoints[file.Key] = new(slice.Cursor, now.ToUnixTimeMilliseconds(), slice.HasGap ? "rolloutGap" : null);
                            batches++;
                        }
                        var delay = TimeSpan.FromSeconds((double)slice.BytesRead / bytesPerSecond) - Stopwatch.GetElapsedTime(begin);
                        if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, stoppingToken);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        store.ReportUnavailableFile(file.Key, now);
                        checkpoints[file.Key] = new(saved?.Cursor, now.ToUnixTimeMilliseconds(), "fileUnavailable");
                        // Limit repeated attempts while the writer moves or replaces files.
                        await Task.Delay(TimeSpan.FromMilliseconds(100), clock, stoppingToken);
                    }
                    warned = false;
                }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Exceptions may contain local paths. Diagnostics expose stable data codes instead.
                    if (!warned) logger.LogWarning("Codex Analytics could not complete its import cycle.");
                    warned = true;
                    await Task.Delay(InventoryInterval, clock, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private CodexAnalyticsFile? NextFile(IReadOnlyList<CodexAnalyticsFile> files,
        IReadOnlyDictionary<string, CodexAnalyticsCheckpoint> checkpoints, DateTimeOffset now, int batches)
    {
        var changed = new List<CodexAnalyticsFile>();
        var fresh = new List<CodexAnalyticsFile>();
        foreach (var file in files)
        {
            if (!checkpoints.TryGetValue(file.Key, out var checkpoint) || checkpoint.Cursor is null)
            {
                if (checkpoint?.Reason != "fileUnavailable" || now.ToUnixTimeMilliseconds() - checkpoint.ScannedMs >= RetryInterval.TotalMilliseconds)
                    fresh.Add(file);
                continue;
            }

            var cursor = checkpoint.Cursor;
            if (checkpoint.Reason == "fileUnavailable" && now.ToUnixTimeMilliseconds() - checkpoint.ScannedMs < RetryInterval.TotalMilliseconds)
                continue;
            if (cursor.ObservedLength >= file.Size && cursor.ScanOffset >= cursor.ObservedLength && checkpoint.ScannedMs >= file.WrittenMs &&
                checkpoint.Reason != "fileUnavailable")
                continue;

            if (cursor.ScanOffset >= cursor.ObservedLength) changed.Add(file);
            else fresh.Add(file);
        }

        // Give the live tail one batch in four while older files make progress.
        if (changed.Count > 0 && (batches % 4 == 0 || fresh.Count == 0))
            return changed.OrderByDescending(file => file.WrittenMs).ThenBy(file => file.Key, StringComparer.Ordinal).First();
        var from = settings.Value.BackfillPriorityFromUtc?.ToUnixTimeMilliseconds();
        var to = settings.Value.BackfillPriorityToUtc?.ToUnixTimeMilliseconds();
        return fresh.OrderByDescending(file => from < to && file.CreatedMs < to && file.WrittenMs >= from)
            .ThenByDescending(file => file.CreatedMs).ThenBy(file => file.Key, StringComparer.Ordinal).FirstOrDefault();
    }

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
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static Inventory Discover(string home, DateTimeOffset now, CancellationToken token)
    {
        var found = new List<CodexAnalyticsFile>();
        var oldest = now.AddMonths(-24).ToUnixTimeMilliseconds();
        var reason = (string?)null;
        var hasRoot = false;
        foreach (var source in new[] { "sessions", "archived_sessions" })
        {
            token.ThrowIfCancellationRequested();
            var root = Path.Combine(home, source);
            try
            {
                _ = File.GetAttributes(root);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                reason ??= "inventoryUnavailable";
                continue;
            }
            if (!CodexLocalPath.IsDirectory(root))
            {
                reason ??= "inventoryUnavailable";
                continue;
            }
            hasRoot = true;
            var directories = new Stack<(string Path, int Depth)>();
            directories.Push((root, 0));
            while (directories.TryPop(out var position))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!CodexLocalPath.IsDirectory(position.Path))
                    {
                        reason ??= "inventoryUnavailable";
                        continue;
                    }
                    foreach (var entry in Directory.EnumerateFileSystemEntries(position.Path))
                    {
                        token.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(entry);
                        var isRollout = name.StartsWith("rollout-", StringComparison.Ordinal) &&
                            name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
                        if (!isRollout && !Directory.Exists(entry)) continue;
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            reason ??= "inventoryUnavailable";
                            continue;
                        }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (position.Depth < MaxDirectoryDepth)
                                directories.Push((entry, position.Depth + 1));
                            else
                                reason ??= "inventoryLimit";
                            continue;
                        }
                        if (!isRollout) continue;

                        var info = new FileInfo(entry);
                        var written = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        if (written < oldest) continue;
                        var created = CreatedHint(name, info.CreationTimeUtc);
                        found.Add(new(CodexAnalyticsStore.Key(Path.GetRelativePath(home, entry)), CodexAnalyticsStore.Key(name),
                            entry, info.Length, created, written));
                        if (found.Count >= FileLimit) return new(found, false, "inventoryLimit");
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    reason ??= "inventoryUnavailable";
                }
            }
        }
        return new(found, reason is null && hasRoot, reason ?? (hasRoot ? null : "rolloutRootsMissing"));
    }

    private static long CreatedHint(string name, DateTime utcFallback)
    {
        if (name.Length > 27 && DateTime.TryParseExact(name.AsSpan(8, 19), "yyyy-MM-dd'T'HH-mm-ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            // Rollout names contain local wall time without a zone. Use a conservative lower bound until the verified header is read.
            return new DateTimeOffset(date, TimeSpan.Zero).AddHours(-14).ToUnixTimeMilliseconds();
        return new DateTimeOffset(utcFallback).ToUnixTimeMilliseconds();
    }

    private sealed record Inventory(IReadOnlyList<CodexAnalyticsFile> Files, bool Complete, string? Reason);
}
