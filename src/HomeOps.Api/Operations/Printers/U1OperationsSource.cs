using System.Text.Json;
using HomeOps.Api.History;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class U1OperationsSource(
    IHttpClientFactory clients, IOptions<OperationsOptions> options, TimeProvider clock,
    IU1Estimator estimator, U1ThumbnailCache thumbnails, ActivityRecorder? history = null,
    U1PrintPreviews? previews = null) : IOperationsSource
{
    internal const string SourceKey = "snapmakerU1";
    internal const string ClientName = SourceKey;
    private static readonly TimeSpan ContinuityLimit = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan MetadataRetry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TerminalRetention = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan HistoryInterval = TimeSpan.FromMinutes(1);
    private readonly U1Options _options = options.Value.SnapmakerU1;
    private string? _query;
    private U1Status? _previous;
    private OperationsReading? _reading;
    private long _previousTimestamp;
    private Job? _job;
    private int _failures;
    private DateTimeOffset _nextHistoryRead;

    public string Key => SourceKey;
    public OperationsSourceOptions Options => _options;
    private int ActiveInterval => Math.Clamp(_options.IntervalSeconds, 3, 20);

    public int IntervalSeconds => _failures > 0
        ? Math.Min(60, Math.Max(10, ActiveInterval) * (1 << Math.Min(_failures - 1, 3)))
        : _job is { TerminalAt: null } ? ActiveInterval : Math.Clamp(_options.IdleIntervalSeconds, ActiveInterval, 60);

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled || U1Moonraker.ParseOrigin(_options.Origin) is not { } origin ||
            _options.ApiKey is { } apiKey && (apiKey.Length > 512 || apiKey.Any(char.IsControl)))
            return new(null, null, NotConfigured: true);

        var started = clock.GetTimestamp();
        var budget = TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 8));
        using var http = clients.CreateClient(ClientName);
        var moonraker = new U1Moonraker(http, origin, _options.ApiKey);
        U1Status status;
        try
        {
            using var core = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            core.CancelAfter(budget - TimeSpan.FromMilliseconds(350));
            _query ??= await moonraker.DiscoverAsync(core.Token);
            var result = await moonraker.StatusAsync(_query, core.Token);
            status = U1Status.Read(result, clock.GetUtcNow());
            if (status.KlippyState is "startup" or "error" or "unknown")
                throw new InvalidDataException("Klippy status is unavailable.");
        }
        catch (Exception error) when (IsReadFailure(error, cancellationToken))
        {
            _failures = Math.Min(5, _failures + 1);
            _query = null;
            throw;
        }

        // A producer can be reachable while repeatedly returning the same sample.
        // Keep the last observation time so the collector can age it independently.
        if (_reading is not null && status.EventTime is { } repeated && repeated == _previous?.EventTime)
        {
            _failures = 0;
            await RefreshHistoryAsync(moonraker, status, budget - clock.GetElapsedTime(started), false, cancellationToken);
            return _reading with { SucceededAt = status.ObservedAt };
        }

        var gap = _previous is null ? TimeSpan.MaxValue : clock.GetElapsedTime(_previousTimestamp, started);
        var sourceReset = _previous?.EventTime is { } previousTime && status.EventTime is { } eventTime &&
            eventTime + .5 < previousTime;
        if (sourceReset || gap > ContinuityLimit)
            _job = null;
        if (sourceReset)
            _query = null;

        var reliableDelta = _failures == 0 && !sourceReset &&
            gap <= TimeSpan.FromSeconds(ActiveInterval + 8) ? gap : (TimeSpan?)null;
        var newRun = status.IsActive && reliableDelta is not null && CountersReset(status, _previous);
        var terminalEdge = (status.Outcome is not null || status.KlippyState == "shutdown") &&
            _previous?.IsActive == true && _previous.KlippyState != "shutdown";
        _failures = 0;
        ObserveJob(status, gap);
        if (_job is { TerminalAt: null, File: not null } job)
        {
            await RefreshFileAsync(moonraker, job, status, budget - clock.GetElapsedTime(started), cancellationToken);
            await RefreshPlanAsync(moonraker, job, status, budget - clock.GetElapsedTime(started), cancellationToken);
        }

        var telemetry = Project(status, reliableDelta);
        await RefreshHistoryAsync(moonraker, status, budget - clock.GetElapsedTime(started), terminalEdge, cancellationToken);
        if (history is not null)
            await RecordCurrentJobAsync(history, status, newRun, cancellationToken);
        if (terminalEdge && status.Outcome == "completed" && previews is not null &&
            _job is { Metadata: { Slicer: not null, Size: { } size }, ThumbnailToken: { } previewToken,
                TerminalAt: { } finished } completed && finished == status.ObservedAt &&
            status.File == completed.File && _previous?.FileSize == size &&
            (status.FileSize is null || status.FileSize == size) &&
            thumbnails.Get(previewToken) is { } preview)
            previews.Record(completed.Id, finished, preview.Content);
        _previous = status;
        _previousTimestamp = started;
        _reading = new(telemetry, status.ObservedAt, telemetry.RunId + "/" + telemetry.State + "/" + telemetry.ActionCode,
            SucceededAt: status.ObservedAt);
        return _reading;
    }

    private async Task RefreshHistoryAsync(U1Moonraker moonraker, U1Status status, TimeSpan budget, bool terminalEdge,
        CancellationToken token)
    {
        if (history is null || (!terminalEdge && status.ObservedAt < _nextHistoryRead) ||
            budget < TimeSpan.FromMilliseconds(650))
            return;

        _nextHistoryRead = status.ObservedAt + HistoryInterval;
        ActivitySample[] jobs;
        using (var request = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            request.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(1_000, budget.TotalMilliseconds - 350)));
            try
            {
                jobs = U1PrintHistory.ReadTerminalJobs(await moonraker.HistoryAsync(request.Token), status.ObservedAt);
            }
            catch (Exception error) when (IsReadFailure(error, token))
            {
                history.RecordCheck("print", status.ObservedAt, false);
                // Some firmware does not expose history. Keep collecting current printer observations.
                return;
            }
        }

        history.RecordCheck("print", status.ObservedAt, true);
        foreach (var job in jobs)
            await history.RecordAsync(job, token);
    }

    private Task RecordCurrentJobAsync(ActivityRecorder recorder, U1Status status, bool newRun, CancellationToken token)
    {
        var job = _job;
        var state = status.KlippyState == "shutdown" ? "interrupted" : status.Outcome switch
        {
            "error" => "failed",
            { } outcome => outcome,
            _ when status.IsActive => status.Paused || status.State == "paused" ? "paused" : "printing",
            _ => status.State == "standby" ? "idle" : "unknown"
        };
        if (job is { TerminalAt: null } && state is "printing" or "paused")
        {
            var current = U1PrintMaterials.FromStatus(status);
            job.MaterialTypes = job.MaterialTypes.Concat(current.Types).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            job.MaterialColors = job.MaterialColors.Concat(current.Colors).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var file = status.File ?? (state is "completed" or "cancelled" or "failed" or "interrupted" ? job?.File : null);
        return recorder.RecordAsync(new("print", status.ObservedAt, state, DurationSeconds: status.JobElapsedSeconds,
            LocalName: file,
            MaterialTypes: job is { MaterialTypes.Length: > 0 } ? job.MaterialTypes : job?.Metadata?.Materials.Types,
            MaterialColors: job is { MaterialColors.Length: > 0 } ? job.MaterialColors : job?.Metadata?.Materials.Colors,
            FilamentMm: status.FilamentUsedMillimeters, NewRun: newRun,
            Inferred: state == "interrupted"), token);
    }

    private void ObserveJob(U1Status status, TimeSpan gap)
    {
        if (status.IsActive && status.KlippyState != "shutdown")
        {
            if (_job is null || _job.TerminalAt.HasValue || FileChanged(_job, status) ||
                CountersReset(status, _previous))
                _job = new Job();
            _job.File ??= status.File;
            _job.ActiveObservations = Math.Min(2, _job.ActiveObservations + 1);
            return;
        }

        if (_job?.TerminalAt is { } terminalAt)
        {
            if (status.ObservedAt - terminalAt >= TerminalRetention || FileChanged(_job, status))
                _job = null;
            return;
        }

        var outcome = status.Outcome ?? (status.KlippyState == "shutdown" ? "error" : null);
        if (_job is not null && outcome is not null && !FileChanged(_job, status) &&
            (status.File is not null || gap <= TimeSpan.FromSeconds(30)))
        {
            // Terminal print_stats fields can remain set for hours, including after a HomeOps restart.
            // Retain a deadline only for a terminal edge observed on an in-memory run.
            _job.TerminalAt = status.ObservedAt;
            _job.Outcome = outcome;
            _job.TerminalStatus = status;
            return;
        }

        _job = null;
    }

    private static bool FileChanged(Job job, U1Status status) =>
        job.File is not null && status.File is not null && !string.Equals(job.File, status.File, StringComparison.Ordinal);

    private static bool CountersReset(U1Status status, U1Status? previous) =>
        previous?.IsActive == true &&
        (status.JobElapsedSeconds is { } elapsed && previous.JobElapsedSeconds is { } lastElapsed &&
            elapsed + 1 < lastElapsed ||
        status.FilePosition is { } position && previous.FilePosition is { } lastPosition &&
            lastPosition - position > 128 ||
        status.FileSize is { } size && previous.FileSize is { } lastSize && size != lastSize);

    private async Task RefreshFileAsync(U1Moonraker moonraker, Job job, U1Status status, TimeSpan remainingBudget,
        CancellationToken cancellationToken)
    {
        if (job.Metadata?.Size is { } size && status.FileSize is { } activeSize && size != activeSize)
        {
            job.Metadata = null;
            job.ThumbnailToken = null;
            job.Plan = null;
            job.NextPlanAttempt = default;
            job.PlanChecked = false;
            job.PlanAttempts = 0;
            job.NextMetadataAttempt = default;
        }

        if (job.Metadata?.ThumbnailIdentity(job.Id) is { } cached)
            job.ThumbnailToken = thumbnails.Use(cached);
        if ((job.Metadata is { } metadata && (metadata.ThumbnailPath is null || job.ThumbnailToken is not null)) ||
            status.ObservedAt < job.NextMetadataAttempt || remainingBudget < TimeSpan.FromMilliseconds(650))
            return;

        job.NextMetadataAttempt = status.ObservedAt + MetadataRetry;
        using var auxiliary = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        auxiliary.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(1_600, remainingBudget.TotalMilliseconds - 350)));
        try
        {
            if (job.Metadata is null)
            {
                var response = await moonraker.MetadataAsync(job.File!, auxiliary.Token);
                var candidate = U1FileMetadata.Read(response, job.File!, clock.GetUtcNow());
                if (candidate.Size is { } reportedSize && status.FileSize is { } sdSize && sdSize != reportedSize)
                    return;
                job.Metadata = candidate;
            }
            if (job.Metadata.ThumbnailIdentity(job.Id) is { } identity)
            {
                job.ThumbnailToken = thumbnails.Use(identity) ?? thumbnails.Store(identity,
                    await moonraker.ThumbnailAsync(identity.Path, auxiliary.Token));
            }
        }
        catch (Exception error) when (IsReadFailure(error, cancellationToken))
        {
            // File metadata and media are optional. A failed auxiliary read cannot age a valid printer sample.
        }
    }

    private static async Task RefreshPlanAsync(U1Moonraker moonraker, Job job, U1Status status, TimeSpan budget,
        CancellationToken token)
    {
        if (job.PlanChecked || job.PlanAttempts >= 3 || job.Metadata is not { Size: { } size, Slicer: not null, EstimatedSeconds: > 0 } metadata ||
            status.FileSize != size || status.File != job.File || status.ObservedAt < job.NextPlanAttempt ||
            budget < TimeSpan.FromSeconds(1))
            return;

        job.NextPlanAttempt = status.ObservedAt + MetadataRetry;
        job.PlanAttempts++;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(2800, budget.TotalMilliseconds - 350)));
        try
        {
            job.Plan = await moonraker.ReadPlanAsync(metadata, request.Token);
            job.PlanChecked = true;
        }
        catch (Exception error) when (IsReadFailure(error, token))
        {
            // Retry optional read-only file evidence on the next bounded interval.
        }
    }

    private U1Telemetry Project(U1Status status, TimeSpan? reliableDelta)
    {
        var job = _job;
        var jobStatus = job?.TerminalStatus ?? status;
        var totalLayers = jobStatus.TotalLayers ?? job?.Metadata?.Layers;
        var state = NonJobState(status);
        string? activity = null;
        string? evidence = null;
        if (job is not null)
        {
            (state, activity, evidence) = JobStage(jobStatus, job, totalLayers);
            if (state == "paused" && !job.ModelLayerSeen) job.PreparationPaused = true;
            if (job.TerminalAt is null)
            {
                // Capture selected options early. Firmware can reset them during finalization.
                if ((state == "preparing" || job.Calibration is null && state != "finalizing") &&
                    status.Calibration is { } options)
                    job.Calibration = MergeCalibration(job.Calibration, options);
                if (status.FlowCalibrationHead is { } head)
                    job.ObservedFlowCalibrationHeads.Add(head);
                if (state == "preparing" && job.Stage == "preparing" && reliableDelta is { } delta)
                    job.PreparationSeconds = (job.PreparationSeconds ?? 0) + delta.TotalSeconds;
            }
            job.Stage = state;
            job.FinalizationSeen |= state == "finalizing";
        }

        var plan = VerifiedPlan(jobStatus, job);
        var estimates = estimator.Estimate(new(jobStatus.ObservedAt, state, job?.ModelLayerSeen == true,
            job is not null ? jobStatus.JobElapsedSeconds : null, job?.PreparationSeconds,
            job?.Metadata?.EstimatedSeconds, job?.Metadata?.ObservedAt, job?.Metadata?.Slicer, jobStatus.DisplayProgress,
            jobStatus.FileProgress, jobStatus.Layer, totalLayers,
            jobStatus.HasPreparationAction && state == "printing" ? null : jobStatus.SpeedFactor,
            jobStatus.FilePosition is { } cursor ? plan?.ProgressAt(cursor) : null,
            plan?.StartupProgress, job?.Calibration,
            plan?.CallsAllPhysicalFlowHeads == true ? jobStatus.ApplicableFlowHeads : null,
            job?.PreparationPaused != true));
        if (job is not null)
        {
            if (state == "preparing") job.LastPreparationWork = estimates.TotalJobRemaining ?? estimates.PrintRemaining;
            if (state == "paused" && estimates.PrintRemaining is null && !job.ModelLayerSeen && job.LastPreparationWork is { } work)
                estimates = estimates with { PrintRemaining = work with { ObservedAt = status.ObservedAt } };
        }
        var jobName = job?.File is { } file ? U1Json.SafeText(file.Split('/', '\\')[^1], 180) : null;
        return new(state, job?.Id, jobName, status.ObservedAt, job?.TerminalAt, activity,
            state == "preparing" ? status.PreparationProgress : null,
            state == "preparing" ? status.PreparationProgressBasis : null,
            job?.Calibration, job is null ? null : jobStatus.Layer, job is null ? null : totalLayers,
            status.Tools, status.Bed, jobStatus.Warnings,
            job?.ThumbnailToken is { } token ? U1ThumbnailCache.PathPrefix + token : null, estimates)
        {
            ConsecutiveActiveObservations = job?.ActiveObservations ?? 0,
            ActionCode = status.ActionCode,
            ObservedFlowCalibrationHeads = job?.ObservedFlowCalibrationHeads.ToArray() ?? [],
            StageEvidence = evidence,
            KlippyState = status.KlippyState,
            LogicalTool = status.LogicalTool,
            DisplayProgress = job is not null ? jobStatus.DisplayProgress : null,
            FileProgress = job is not null ? jobStatus.FileProgress : null,
            LayerTotalSource = job is null ? null : jobStatus.TotalLayers is not null ? "printer" :
                job.Metadata?.Layers is not null ? "fileMetadata" : null
        };
    }

    private static U1M73Profile? VerifiedPlan(U1Status status, Job? job) =>
        job is { Metadata.Size: { } size } && size == status.FileSize && job.File == status.File ? job.Plan : null;

    private static string NonJobState(U1Status status) =>
        status.KlippyState == "shutdown" ? "unknown" :
        status.State == "standby" || status.Outcome is not null ? "idle" : "unknown";

    private static (string State, string? Activity, string Evidence) JobStage(U1Status status, Job job, int? totalLayers)
    {
        if (job.Outcome is { } terminal)
            return (terminal, null, status.Outcome is not null ? "printStatsTerminal" : "klippyShutdown");

        var hadModelLayer = job.ModelLayerSeen;
        job.ModelLayerSeen |= status.Layer > 0 && !status.HasPreparationAction;
        if (status.Paused || status.State == "paused")
            return ("paused", status.Action, "printerPause");

        // The verified macro byte is stronger than the layer count, which can retain its last zero-based value.
        if (job.ModelLayerSeen && VerifiedPlan(status, job)?.EndMacroByte is { } macro && status.FilePosition >= macro)
            return ("finalizing", "Finishing print file", "verifiedEndMacro");

        // Without a verified macro, pair the final layer with an end action or the metadata end cursor.
        if (job.ModelLayerSeen && totalLayers is > 0 && status.Layer >= totalLayers)
        {
            if (status.ActionCode == 135)
                return ("finalizing", status.Action, "finalLayerAndUnloadAction");
            if (job.Metadata?.EndByte is { } end && status.FilePosition >= end)
                return ("finalizing", "Finishing print file", "finalLayerAndFileEnd");
        }
        if (job.FinalizationSeen)
            return ("finalizing", status.Action ?? "Finishing print", "observedFinalization");
        if (job.ModelLayerSeen)
            return ("printing", status.Action ?? "Printing model", hadModelLayer ? "observedModelLayer" : "positiveModelLayer");
        if (status.Layer == 0 || status.HasPreparationAction)
            return ("preparing", status.Action ?? "Preparing print", status.HasPreparationAction ? "preparationAction" : "zeroLayer");

        return ("unknown", status.Action ?? "Waiting for print phase", "unclassifiedActiveJob");
    }

    private static U1Calibration MergeCalibration(U1Calibration? old, U1Calibration current) =>
        new(SelectedOption(old?.BedLeveling, current.BedLeveling),
            SelectedOption(old?.Flow, current.Flow), SelectedOption(old?.Shaper, current.Shaper),
            current.Flow == true ? current.FlowTools : old?.FlowTools);

    private static bool? SelectedOption(bool? previous, bool? current) =>
        previous == true ? true : current ?? previous;

    private static bool IsReadFailure(Exception error, CancellationToken token) =>
        !token.IsCancellationRequested &&
        error is HttpRequestException or JsonException or IOException or InvalidDataException or OperationCanceledException;

    private sealed class Job
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal string? File { get; set; }
        internal int ActiveObservations { get; set; }
        internal bool ModelLayerSeen { get; set; }
        internal bool FinalizationSeen { get; set; }
        internal string? Stage { get; set; }
        internal double? PreparationSeconds { get; set; }
        internal bool PreparationPaused { get; set; }
        internal U1Calibration? Calibration { get; set; }
        internal SortedSet<int> ObservedFlowCalibrationHeads { get; } = [];
        internal DateTimeOffset? TerminalAt { get; set; }
        internal string? Outcome { get; set; }
        internal U1Status? TerminalStatus { get; set; }
        internal U1FileMetadata? Metadata { get; set; }
        internal string[] MaterialTypes { get; set; } = [];
        internal string[] MaterialColors { get; set; } = [];
        internal DateTimeOffset NextMetadataAttempt { get; set; }
        internal U1M73Profile? Plan { get; set; }
        internal DateTimeOffset NextPlanAttempt { get; set; }
        internal bool PlanChecked { get; set; }
        internal int PlanAttempts { get; set; }
        internal U1Estimate<double>? LastPreparationWork { get; set; }
        internal string? ThumbnailToken { get; set; }
    }
}
