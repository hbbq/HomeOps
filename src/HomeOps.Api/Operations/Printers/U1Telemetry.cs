namespace HomeOps.Api.Operations;

internal sealed class U1Options : OperationsSourceOptions
{
    public U1Options()
    {
        Enabled = false;
        IntervalSeconds = 5;
        TimeoutSeconds = 7;
        StaleAfterSeconds = 45;
    }

    public string Origin { get; set; } = "";
    public string? ApiKey { get; set; }
    public int IdleIntervalSeconds { get; set; } = 25;
    public int NormalPreparationSeconds { get; set; } = 315;
    public int FlowPreparationSecondsPerHead { get; set; } = 210;
    public int? BedLevelingPreparationSeconds { get; set; } = 405;
}

internal sealed record U1Telemetry(
    string State, string? RunId, string? JobName, DateTimeOffset ObservedAt, DateTimeOffset? TerminalAt,
    string? Activity, double? PreparationProgress, string? PreparationProgressBasis, U1Calibration? SelectedCalibration,
    int? Layer, int? TotalLayers, U1Tool[] Tools, U1Temperature Bed, string[] Warnings, string? ThumbnailUrl,
    U1Estimates Estimates)
{
    public int SchemaVersion => 1;
    public int ConsecutiveActiveObservations { get; init; }
    public int? ActionCode { get; init; }
    public int[] ObservedFlowCalibrationHeads { get; init; } = [];
    public string? StageEvidence { get; init; }
    public string? KlippyState { get; init; }
    public int? LogicalTool { get; init; }
    public double? DisplayProgress { get; init; }
    public double? FileProgress { get; init; }
    public string? LayerTotalSource { get; init; }
}

internal sealed record U1Tool(int Number, double? Temperature, double? Target, string State,
    string? Material, string? Color);
internal sealed record U1Temperature(double? Temperature, double? Target);
internal sealed record U1Calibration(bool? BedLeveling, bool? Flow, bool? Shaper, bool?[]? FlowTools);

internal sealed record U1Estimate<T>(T Value, string Scope, string Source, string Confidence, DateTimeOffset ObservedAt);

internal sealed record U1Estimates(
    U1Estimate<double>? JobElapsed = null,
    U1Estimate<double>? PreparationElapsed = null,
    U1Estimate<double>? SlicerDuration = null,
    U1Estimate<double>? ModelProgress = null,
    U1Estimate<double>? PrintRemaining = null,
    U1Estimate<double>? TotalJobRemaining = null,
    U1Estimate<DateTimeOffset>? CompletionTime = null,
    U1Estimate<double>? PreparationRemaining = null,
    string? Uncertainty = null);

// Durations are seconds, progress is a fraction, and completion time is UTC.
// The clock belongs to the sample. A forecast may use older evidence and carry its own observation time.
internal sealed record U1EstimationInput(
    DateTimeOffset ObservedAt, string State, bool ModelLayerSeen, double? JobElapsedSeconds,
    double? ObservedPreparationSeconds, double? SlicerDurationSeconds, DateTimeOffset? SlicerObservedAt,
    string? Slicer, double? DisplayProgress, double? FileProgress,
    int? Layer, int? TotalLayers, double? SpeedFactor,
    double? FileM73Progress = null, double? StartupM73Progress = null, U1Calibration? Calibration = null,
    int? ApplicableFlowHeads = null, bool PreparationTimingReliable = true);

internal interface IU1Estimator
{
    U1Estimates Estimate(U1EstimationInput input);
}

internal sealed class ProvisionalU1Estimator : IU1Estimator
{
    public U1Estimates Estimate(U1EstimationInput input)
    {
        var jobElapsed = Measure(input.JobElapsedSeconds, "job", "printerTotalDuration", "observed", input.ObservedAt);
        var prepElapsed = Measure(input.ObservedPreparationSeconds, "preparation", "observedPreparation", "observed",
            input.ObservedAt);
        var slicer = input.SlicerObservedAt is { } slicerObserved
            ? Measure(input.SlicerDurationSeconds, "slicerPlan", "slicerMetadata", "provisional", slicerObserved) : null;

        U1Estimate<double>? progress = null;
        U1Estimate<double>? remaining = null;
        if (input.ModelLayerSeen && input.Layer > 0)
        {
            // Klipper falls back to virtual SD byte progress when no M73 P is available.
            // A distinct whole percent from a known Orca plan is useful provisional evidence.
            if (input.Slicer is "SnapmakerOrca" or "OrcaSlicer" &&
                input.DisplayProgress is { } display && input.FileProgress is { } file &&
                Math.Abs(display - file) >= .005 &&
                Math.Abs(display * 100 - Math.Round(display * 100)) < .001)
            {
                progress = new(display, "model", "slicerDisplay", "provisional", input.ObservedAt);
                if (input.State == "printing" && display is >= .03 and <= .95 &&
                    input.SpeedFactor is >= .99 and <= 1.01 && slicer is { Value: > 0 })
                {
                    remaining = new(slicer.Value * (1 - display), "slicerPlan", "slicerPlanFromDisplayProgress",
                        "provisional", input.ObservedAt);
                }
            }
            else if (input.TotalLayers is > 0 && input.Layer <= input.TotalLayers)
            {
                progress = new((double)input.Layer.Value / input.TotalLayers.Value,
                    "model", "layerFraction", "provisional", input.ObservedAt);
            }
        }

        return new(jobElapsed, prepElapsed, slicer, progress, remaining);
    }

    private static U1Estimate<double>? Measure(double? value, string scope, string source, string confidence,
        DateTimeOffset observedAt) => value is { } number ? new(number, scope, source, confidence, observedAt) : null;
}
