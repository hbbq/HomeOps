using HomeOps.Api.History;

namespace HomeOps.Api.Operations;

internal static class RoborockHistory
{
    internal static ActivitySample Observe(RoborockStatus status, RoborockTelemetry telemetry, bool restarted)
    {
        var cleaningInProgress = status.InCleaningCode is 1 or 2 or 3;
        var state = telemetry.State switch
        {
            "cleaning" or "paused" => telemetry.State,
            "returning" when telemetry.CleaningSeconds.HasValue => "returning",
            "charging" when !cleaningInProgress => "docked",
            "idle" when !cleaningInProgress => "idle",
            "error" when !cleaningInProgress && telemetry.ErrorCode != 12 => "interrupted",
            _ => "unknown",
        };
        return new("cleaning", telemetry.ObservedAt, state, DurationSeconds: telemetry.CleaningSeconds,
            AreaM2: telemetry.CleanedAreaM2, NewRun: restarted, Inferred: state == "interrupted");
    }
}

internal sealed record RoborockCleaningRecord(
    long StartedUnixSeconds, long FinishedUnixSeconds, int DurationSeconds, double AreaM2, bool Completed)
{
    internal ActivitySample? ToSample(DateTimeOffset observedAt)
    {
        if (StartedUnixSeconds <= 0 || FinishedUnixSeconds < StartedUnixSeconds ||
            FinishedUnixSeconds > observedAt.ToUnixTimeSeconds() || DurationSeconds < 0 ||
            !double.IsFinite(AreaM2) || AreaM2 < 0)
            return null;

        return new("cleaning", observedAt, Completed ? "completed" : "interrupted",
            DurationSeconds: DurationSeconds, AreaM2: AreaM2,
            StartedAt: DateTimeOffset.FromUnixTimeSeconds(StartedUnixSeconds),
            FinishedAt: DateTimeOffset.FromUnixTimeSeconds(FinishedUnixSeconds));
    }
}
