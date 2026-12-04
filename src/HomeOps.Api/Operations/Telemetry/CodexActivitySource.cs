using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal enum CodexActivityLocalMode { Legacy, Shadow, Shared }

internal sealed class CodexActivityOptions : OperationsSourceOptions
{
    public string SessionsPath { get; set; } = "";
    public string WorkspacePath { get; set; } = "../../../";
    public string WorktreesPath { get; set; } = "../../../../AgentWork";
    public string CheckpointPath { get; set; } = "App_Data/operations/codex-activity-v1.json";
    public string ShadowReportPath { get; set; } = "App_Data/operations/codex-activity-shadow-v1.json";
    public CodexActivityLocalMode LocalMode { get; set; } = CodexActivityLocalMode.Legacy;
    public bool IncludeAccountUsage { get; set; } = true;
}

internal sealed class CodexActivitySource(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment,
    TimeProvider timeProvider,
    ICodexAppServer appServer,
    CodexActivityHistoryAdapter? history = null,
    ILogger<CodexActivitySource>? logger = null) : IOperationsSource
{
    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
        MaxRecursionDepth = 4
    };
    private const long ColdStartBytes = 1024L * 1024 * 1024;
    private const long BytesPerPoll = 384L * 1024 * 1024;
    private const int MaxRollouts = 4096;
    private readonly CodexActivityOptions options = settings.Value.CodexActivity;
    private CodexActivityCheckpoint? checkpoint;
    private CodexActivityAccount? account;
    internal long LastLegacyScanBytes { get; private set; }
    internal long LastLegacyCheckpointBytes { get; private set; }

    public string Key => "codexActivity";
    public OperationsSourceOptions Options => options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var accountTask = TryReadAccountAsync(now, cancellationToken);
        LastLegacyScanBytes = 0;
        LastLegacyCheckpointBytes = 0;

        if (options.LocalMode == CodexActivityLocalMode.Shared)
        {
            var data = ReadShared(now, cancellationToken);
            return new(data with { Account = await accountTask }, data.ObservedThrough);
        }

        if (options.LocalMode != CodexActivityLocalMode.Shadow)
            return await ReadLegacyAsync(now, accountTask, cancellationToken);

        var legacyTask = TimedLegacyAsync();
        var sharedStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var shared = ReadShared(now, cancellationToken);
        var sharedElapsed = System.Diagnostics.Stopwatch.GetElapsedTime(sharedStart);
        var (legacy, legacyElapsed) = await legacyTask;
        if (legacy.Data is CodexActivityData legacyData)
        {
            try
            {
                await CodexActivityShadowReport.SaveAsync(options.ShadowReportPath, environment, now, legacyData, shared,
                    LastLegacyScanBytes, LastLegacyCheckpointBytes, legacyElapsed, sharedElapsed, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                logger?.LogWarning("Could not save the Codex Activity shadow report ({FailureType})", exception.GetType().Name);
            }
        }
        return legacy;

        async Task<(OperationsReading Reading, TimeSpan Elapsed)> TimedLegacyAsync()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var reading = await ReadLegacyAsync(now, accountTask, cancellationToken);
            return (reading, System.Diagnostics.Stopwatch.GetElapsedTime(start));
        }
    }

    private CodexActivityData ReadShared(DateTimeOffset now, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            return history?.Read(now, null, token) ?? UnknownShared("historyNotConfigured");
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger?.LogWarning("Could not read the shared Codex Activity history ({FailureType})", exception.GetType().Name);
            return UnknownShared("historyUnavailable");
        }
    }

    private static CodexActivityData UnknownShared(string reason) => CodexActivityProjection.Unknown(null) with
    {
        UsesSharedHistory = true,
        CoverageReasons = [reason]
    };

    private async Task<OperationsReading> ReadLegacyAsync(DateTimeOffset now, Task<CodexActivityAccount?> accountTask,
        CancellationToken cancellationToken)
    {
        var contentRoot = environment.ContentRootPath;
        var path = options.SessionsPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(codexHome) && string.IsNullOrWhiteSpace(userProfile))
                return new(CodexActivityProjection.Unknown(await accountTask), null);
            path = Path.Combine(string.IsNullOrWhiteSpace(codexHome) ? Path.Combine(userProfile, ".codex") : codexHome, "sessions");
        }

        var root = Path.GetFullPath(path, contentRoot);
        if (!Directory.Exists(root))
            return new(CodexActivityProjection.Unknown(await accountTask), null);

        var workspace = Path.GetFullPath(options.WorkspacePath, contentRoot);
        var worktrees = Path.GetFullPath(options.WorktreesPath, contentRoot);
        var mapper = new CodexActivityProjects(workspace, worktrees);
        var storage = string.IsNullOrWhiteSpace(options.CheckpointPath) ? null : Path.GetFullPath(options.CheckpointPath, contentRoot);
        // Rebuild checkpoints whose per-day buckets were pruned for the shorter history.
        var configuration = Digest(string.Join('\n', root, workspace, worktrees, "history-14"));
        checkpoint ??= await LoadAsync(storage, configuration, cancellationToken);
        var copied = new Dictionary<string, CodexActivityRolloutState>(checkpoint.Rollouts, StringComparer.Ordinal);
        var retention = now.AddDays(-(CodexActivityProjection.HistoryDays + 1));
        var recentRetention = now.AddDays(-9);
        var changed = false;
        foreach (var pair in copied.Where(pair => pair.Value.FileUpdatedAt < retention).ToArray())
        {
            copied.Remove(pair.Key);
            changed = true;
        }

        var candidates = Directory.EnumerateFiles(root, "rollout-*.jsonl", Enumeration)
            .Select(candidate => new FileInfo(candidate))
            .Where(info => info.LastWriteTimeUtc >= retention && info.Length > 0)
            .OrderByDescending(info => info.LastWriteTimeUtc).Take(MaxRollouts + 1).ToArray();
        var complete = true;
        var historyComplete = true;
        if (candidates.Length > MaxRollouts)
            MarkIncomplete(candidates[^1].LastWriteTimeUtc);

        long remaining = copied.Count == 0 ? ColdStartBytes : BytesPerPoll;
        foreach (var candidate in candidates.Take(MaxRollouts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = Digest(Path.GetRelativePath(root, candidate.FullName).Replace('\\', '/'));
            copied.TryGetValue(key, out var state);
            if (state is not null && state.FileUpdatedAt == (DateTimeOffset)candidate.LastWriteTimeUtc &&
                state.ReachedEnd && state.ScannedLength == candidate.Length)
                continue;

            if (remaining <= 0)
            {
                MarkIncomplete(candidate.LastWriteTimeUtc);
                break;
            }

            try
            {
                var result = await CodexActivityRollout.AdvanceAsync(candidate.FullName, candidate.LastWriteTimeUtc, state,
                    mapper, now, remaining, cancellationToken);
                remaining -= result.ScannedBytes;
                LastLegacyScanBytes += result.ScannedBytes;
                copied[key] = result.State;
                changed |= result.State != state;
                if (result.BudgetExhausted) MarkIncomplete(candidate.LastWriteTimeUtc);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A log may move/remove itself while we read. Retain already indexed statistics.
                MarkIncomplete(candidate.LastWriteTimeUtc);
            }
        }

        if (copied.Count > MaxRollouts)
        {
            foreach (var (key, state) in copied.OrderByDescending(pair => pair.Value.FileUpdatedAt).Skip(MaxRollouts).ToArray())
            {
                MarkIncomplete(state.FileUpdatedAt);
                copied.Remove(key);
            }
            changed = true;
        }

        var next = new CodexActivityCheckpoint(configuration, copied);
        if (changed && storage is not null)
            LastLegacyCheckpointBytes = await SaveAsync(storage, next, cancellationToken);
        checkpoint = next;
        var accountProjection = await accountTask;
        var verified = copied.Values.Where(row => row.SessionHash is not null).ToArray();
        if (candidates.Length > 0 && verified.Length == 0)
            historyComplete = false;
        var data = candidates.Any(row => row.LastWriteTimeUtc >= recentRetention) &&
                   !verified.Any(row => row.FileUpdatedAt >= recentRetention)
            ? CodexActivityProjection.Unknown(accountProjection)
            : CodexActivityProjection.Build(verified, now, complete, accountProjection, historyComplete);
        // A successful local scan itself is fresh evidence, even when it finds no activity.
        return new(data, now);

        void MarkIncomplete(DateTimeOffset modified)
        {
            historyComplete = false;
            if (modified >= recentRetention)
                complete = false;
        }
    }

    private async Task<CodexActivityAccount?> TryReadAccountAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!options.IncludeAccountUsage) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (await appServer.ReadAccountUsageAsync(timeout.Token) is { } response &&
                CodexActivityProjection.ReadAccount(response, now) is { } parsed)
                account = parsed;
            else if (account is not null)
                account = account with { IsStale = true };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is IOException or UnauthorizedAccessException or InvalidDataException or
                OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception or JsonException or InvalidOperationException)
        {
            if (account is not null) account = account with { IsStale = true };
        }
        return account;
    }

    private static async Task<CodexActivityCheckpoint> LoadAsync(string? path, string configuration, CancellationToken token)
    {
        if (path is not null)
        {
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length <= 24 * 1024 * 1024 &&
                    await JsonSerializer.DeserializeAsync<CodexActivityCheckpoint>(stream, cancellationToken: token)
                        is { } loaded && loaded.Configuration == configuration && loaded.Rollouts.Count <= MaxRollouts)
                    return loaded;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                // An absent/obsolete checkpoint can be rebuilt from the local logs.
            }
        }
        return new(configuration, new(StringComparer.Ordinal));
    }

    private static async Task<long> SaveAsync(string path, CodexActivityCheckpoint index, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            long bytes;
            await using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, index, cancellationToken: token);
                await stream.FlushAsync(token);
                bytes = stream.Length;
            }
            File.Move(pending, path, overwrite: true);
            return bytes;
        }
        finally
        {
            File.Delete(pending);
        }
    }

    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}

internal sealed record CodexActivityCheckpoint(string Configuration, Dictionary<string, CodexActivityRolloutState> Rollouts);
