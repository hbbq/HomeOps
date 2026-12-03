using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class U1FullJobEstimator(IOptions<OperationsOptions> options) : IU1Estimator
{
    private readonly U1Options _options = options.Value.SnapmakerU1;
    private readonly ProvisionalU1Estimator _baseline = new();

    public U1Estimates Estimate(U1EstimationInput input)
    {
        var estimates = _baseline.Estimate(input);
        if (input.State is not ("printing" or "preparing" or "paused") ||
            input.Slicer is not ("SnapmakerOrca" or "OrcaSlicer") || estimates.SlicerDuration is not { Value: > 0 } plan)
            return estimates;

        var now = input.ObservedAt;
        var nominal = input.SpeedFactor is >= .99 and <= 1.01;
        if (input.ModelLayerSeen && input.FileM73Progress == 1)
            return estimates with { PrintRemaining = null };
        if (input.ModelLayerSeen && input.Layer > 0 && nominal && input.FileM73Progress is >= 0 and < 1)
        {
            // Same step function as Phase 2C D, using the last fully passed M73 P command.
            var progress = input.FileM73Progress.Value;
            var work = plan.Value * (1 - progress);
            estimates = estimates with
            {
                ModelProgress = new(progress, "model", "m73FileCheckpoint", "provisional", now),
                PrintRemaining = new(work, "slicerPlan", "m73FileCheckpoint", "provisional", now)
            };
            return input.State == "printing" ? WithFinish(estimates, work, "m73FileCheckpoint", now) : estimates;
        }

        if (input.State != "preparing") return estimates;

        // The slicer already plans some pre-layer work. Replace that portion with wall-clock preparation.
        var startup = input.StartupM73Progress;
        var modelBudget = plan.Value * (1 - (startup ?? 0));
        estimates = estimates with { PrintRemaining = new(modelBudget, startup.HasValue ? "afterPreparation" : "slicerPlan",
            startup.HasValue ? "m73StartupCheckpoint" : "slicerMetadata", "provisional", now) };
        var (allowance, uncertainty) = PreparationAllowance(input);
        if (uncertainty is not null)
            return estimates with { Uncertainty = uncertainty };
        if (!nominal)
            return estimates with { Uncertainty = "Full ETA unavailable at this speed" };
        if (!startup.HasValue)
            return estimates with { Uncertainty = "Slicer startup timing unavailable" };
        if (!input.PreparationTimingReliable || input.JobElapsedSeconds is not { } elapsed || elapsed >= allowance)
            return estimates with { Uncertainty = "Preparation time uncertain" };

        var prep = allowance - elapsed;
        return WithFinish(estimates with { PreparationRemaining = new(prep, "preparation", "preparationAllowance", "provisional", now) },
            prep + modelBudget, "preparationAllowanceAndM73Plan", now);
    }

    private (double Seconds, string? Uncertainty) PreparationAllowance(U1EstimationInput input)
    {
        if (input.Calibration is not { BedLeveling: not null, Flow: not null, Shaper: false } selection)
            return (0, "Preparation options uncertain");
        if (selection.BedLeveling == true && _options.BedLevelingPreparationSeconds is not (> 0 and <= 3600))
            return (0, "Bed leveling time unmeasured");
        if (selection.Flow == true && input.ApplicableFlowHeads is not (>= 1 and <= 4))
            return (0, "Flow calibration heads unconfirmed");

        var normal = Math.Clamp(_options.NormalPreparationSeconds, 1, 3600);
        var flow = selection.Flow == true ? input.ApplicableFlowHeads!.Value * Math.Clamp(_options.FlowPreparationSecondsPerHead, 1, 3600) : 0;
        var bed = selection.BedLeveling == true ? _options.BedLevelingPreparationSeconds!.Value : 0;
        return (normal + flow + bed, null);
    }

    private static U1Estimates WithFinish(U1Estimates estimates, double seconds, string source, DateTimeOffset now) =>
        estimates with
        {
            TotalJobRemaining = new(seconds, "job", source, "provisional", now),
            CompletionTime = new(now.AddSeconds(seconds), "job", source, "provisional", now)
        };
}
