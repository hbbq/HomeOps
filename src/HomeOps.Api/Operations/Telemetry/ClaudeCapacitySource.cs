using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class ClaudeCapacityOptions : OperationsSourceOptions
{
    public ClaudeCapacityOptions()
    {
        Enabled = false;
        IntervalSeconds = 900;
        TimeoutSeconds = 25;
        StaleAfterSeconds = 2100;
    }

    public string ExecutablePath { get; set; } = "";
    public string ExpectedVersion { get; set; } = "2.1.358";
    public string HistoryPath { get; set; } = "App_Data/operations/claude-capacity-v1.json";
    public int RetentionDays { get; set; } = 30;
}

internal sealed record ClaudeCapacityWindow(string Id, string Label, decimal? UsedPercent,
    decimal? RemainingPercent, int? WindowMinutes, DateTimeOffset? ResetsAt, string Status)
{
    public string? ModelScope => ClaudeCapacityClient.ModelScope(Id);
}

internal sealed record ClaudeExtraUsage(bool? IsEnabled, long? UsedMinorUnits, long? LimitMinorUnits,
    decimal? UtilizationPercent, string? Currency);

internal sealed record ClaudeCapacitySample(DateTimeOffset ReceivedAt, IReadOnlyList<ClaudeCapacityWindow> Windows,
    ClaudeExtraUsage? ExtraUsage);

internal sealed record ClaudeCapacityPoint(DateTimeOffset Timestamp, string WindowId, decimal UsedPercent,
    DateTimeOffset? ResetsAt, DateTimeOffset? NominalStartAt, int Segment);

internal sealed record ClaudeCapacityData(IReadOnlyList<ClaudeCapacityWindow> Windows,
    IReadOnlyList<ClaudeCapacityPoint> History, ClaudeExtraUsage? ExtraUsage, string FreshnessEvidence);

internal sealed record ClaudeCapacityDiagnostics(string? Reason = null, DateTimeOffset? RetryAt = null,
    bool Halted = false, bool HistoryWriteFailed = false);

internal sealed record ClaudeCapacitySnapshot(OperationsSourceSnapshot Source, ClaudeCapacityDiagnostics Diagnostics);

internal interface IClaudeCapacityClient
{
    Task<ClaudeCapacitySample> ReadAsync(CancellationToken cancellationToken);
}

internal sealed class ClaudeCapacityException(string reason, bool haltUntilRestart = false)
    : Exception("Claude capacity read failed.")
{
    internal string Reason { get; } = reason;
    internal bool HaltUntilRestart { get; } = haltUntilRestart;
}

internal sealed class ClaudeCapacitySource(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment,
    IClaudeCapacityClient client,
    TimeProvider clock) : IOperationsSource
{
    internal const string SourceKey = "claudeCapacity";

    private readonly ClaudeCapacityOptions _options = settings.Value.ClaudeCapacity;
    private readonly ClaudeCapacityHistory _history = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ClaudeCapacityDiagnostics _diagnostics = new();
    private bool _historyLoaded;
    private bool _historyDirty;
    private int _failures;

    public string Key => SourceKey;
    public OperationsSourceOptions Options => _options;
    internal int RetentionDays => Math.Clamp(_options.RetentionDays, 1, 30);
    internal ClaudeCapacityDiagnostics Diagnostics => Volatile.Read(ref _diagnostics);

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return new(null, null, NotConfigured: true);
        if (!await _gate.WaitAsync(0, cancellationToken))
            throw new OperationsDeferredException();

        try
        {
            var now = clock.GetUtcNow();
            var historyPath = PrepareHistory(now);
            if (Diagnostics.Halted || Diagnostics.RetryAt is { } retryAt && now < retryAt)
                throw new OperationsDeferredException();

            ClaudeCapacitySample sample;
            try
            {
                sample = await client.ReadAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                now = clock.GetUtcNow();
                if (sample.ReceivedAt > now.AddSeconds(5) || sample.ReceivedAt < now.AddMinutes(-2))
                    throw new ClaudeCapacityException("invalidObservationTime");
            }
            catch (ClaudeCapacityException error)
            {
                RecordFailure(error.Reason, error.HaltUntilRestart);
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RecordFailure("timeoutOrCancelled", false);
                throw;
            }
            catch (Exception)
            {
                RecordFailure("nativeClientUnavailable", false);
                throw new ClaudeCapacityException("nativeClientUnavailable");
            }

            _failures = 0;
            Volatile.Write(ref _diagnostics, Diagnostics with { Reason = null, RetryAt = null });
            if (historyPath is not null)
            {
                var interval = TimeSpan.FromSeconds(Math.Clamp(_options.IntervalSeconds, 1, 86_400));
                _historyDirty |= _history.Record(sample, now, RetentionDays, interval);
                FlushHistory(historyPath);
            }

            var data = new ClaudeCapacityData(sample.Windows, _history.Project(now, RetentionDays),
                sample.ExtraUsage, "liveScopedArray");
            return new(data, sample.ReceivedAt, SucceededAt: sample.ReceivedAt);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? PrepareHistory(DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(_options.HistoryPath))
            return null;
        try
        {
            var path = Path.GetFullPath(_options.HistoryPath, environment.ContentRootPath);
            if (!_historyLoaded)
            {
                _history.Load(path, now, RetentionDays);
                _historyLoaded = true;
            }
            _historyDirty |= _history.Prune(now, RetentionDays);
            FlushHistory(path);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Volatile.Write(ref _diagnostics, Diagnostics with { HistoryWriteFailed = true });
            return null;
        }
    }

    private void FlushHistory(string path)
    {
        if (!_historyDirty)
            return;
        try
        {
            _history.Save(path);
            _historyDirty = false;
            Volatile.Write(ref _diagnostics, Diagnostics with { HistoryWriteFailed = false });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Volatile.Write(ref _diagnostics, Diagnostics with { HistoryWriteFailed = true });
        }
    }

    private void RecordFailure(string reason, bool halt)
    {
        DateTimeOffset? retryAt = null;
        if (!halt)
        {
            _failures = Math.Min(_failures + 1, 6);
            var interval = Math.Clamp(_options.IntervalSeconds, 1, 86_400);
            var delay = Math.Min(interval * (1 << (_failures - 1)), Math.Max(interval, 3600));
            retryAt = clock.GetUtcNow().AddSeconds(delay);
        }
        Volatile.Write(ref _diagnostics, Diagnostics with { Reason = reason, RetryAt = retryAt, Halted = halt });
    }
}
