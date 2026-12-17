namespace HomeOps.Api.Operations;

internal sealed record RoborockStatus(
    int StateCode,
    int BatteryPercent,
    int CleaningSeconds,
    double CleanedAreaM2,
    int? FanPowerCode,
    int? InCleaningCode,
    int? ErrorCode,
    string? Error);

internal sealed record RoborockTelemetry(
    string State,
    int BatteryPercent,
    int? CleaningSeconds,
    double? CleanedAreaM2,
    string? SuctionMode,
    int? ErrorCode,
    string? Error,
    DateTimeOffset ObservedAt,
    RoborockMap? Map = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool? CleaningFinished { get; init; }
}

internal sealed record RoborockMap(
    string Url, DateTimeOffset FetchedAt, DateTimeOffset FreshUntil,
    long Run = 0, RoborockMapGeometry? Geometry = null);

internal sealed record RoborockMapGeometry(
    RoborockMapRectangle Image, RoborockMapPoint Robot, int? RoomId,
    RoborockMapRectangle? Room, RoborockMapRectangle? RecentPath, string? RoomLabel = null);

internal sealed record RoborockMapRectangle(double X, double Y, double Width, double Height);
internal sealed record RoborockMapPoint(double X, double Y);

internal sealed class RoborockState
{
    private static readonly TimeSpan RunTrackingGap = TimeSpan.FromMinutes(2);
    private const int StartupCleaningSeconds = 10;
    private DateTimeOffset? lastRunObservationAt;
    private string? lastRunState;
    private int? lastInCleaningCode;
    private (int Seconds, double AreaM2)? runCounters;
    private bool standaloneReturn;

    internal long RunGeneration { get; private set; }
    internal bool RunRestarted { get; private set; }

    internal RoborockTelemetry Observe(RoborockStatus status, DateTimeOffset observedAt)
    {
        RunRestarted = false;
        var errorCode = status.ErrorCode is > 0 ? status.ErrorCode : null;
        var state = NormalizeState(status.StateCode, errorCode);
        var runEnded = status.StateCode is 2 or 3 or 4 or 7 or 8 or 9 or 13 or 100 or 101;
        if (runEnded || (lastRunObservationAt is { } lastObservation && observedAt - lastObservation > RunTrackingGap))
        {
            lastRunObservationAt = null;
            lastRunState = null;
            lastInCleaningCode = null;
            runCounters = null;
        }

        var hasRunEvidence = !runEnded
            && (status.InCleaningCode is 1 or 2 or 3 || lastRunObservationAt is not null);
        var returningWithoutCleaning = state == "returning" && !hasRunEvidence;
        // A manual return needs its own map generation even when there are no cleaning counters.
        if (returningWithoutCleaning && !standaloneReturn)
            RunGeneration++;
        standaloneReturn = returningWithoutCleaning;

        if (state == "paused" && !hasRunEvidence)
        {
            state = "idle";
        }

        // The firmware can clear in_cleaning before it starts returning to the dock.
        var trackRun = state == "cleaning" || (hasRunEvidence && state is "paused" or "returning" or "error");
        if (trackRun)
        {
            var validCounters = status.CleaningSeconds >= 0
                && double.IsFinite(status.CleanedAreaM2)
                && status.CleanedAreaM2 >= 0;
            // A new run can begin before the next poll sees the dock. The S5 reports zero area
            // at startup, including when a short previous run ended before measuring any area.
            var cleaningFlagRestarted = lastRunState == "cleaning" && lastInCleaningCode == 0
                && status.InCleaningCode is (1 or 2 or 3)
                && status.CleaningSeconds <= StartupCleaningSeconds && status.CleanedAreaM2 == 0;
            var restarted = validCounters && state == "cleaning" && runCounters is { } previousRun
                && status.CleaningSeconds < previousRun.Seconds
                && (status.CleanedAreaM2 < previousRun.AreaM2 || status.CleanedAreaM2 == 0)
                && (lastRunState == "returning" || cleaningFlagRestarted);
            if (lastRunObservationAt is null || restarted)
            {
                RunGeneration++;
                runCounters = null;
                RunRestarted = restarted;
            }

            // Keep time and area from the same observation when either counter regresses.
            if (validCounters && (runCounters is not { } previous
                    || (status.CleaningSeconds >= previous.Seconds && status.CleanedAreaM2 >= previous.AreaM2)))
            {
                runCounters = (status.CleaningSeconds, status.CleanedAreaM2);
            }

            lastRunObservationAt = observedAt;
            lastRunState = state;
            lastInCleaningCode = status.InCleaningCode;
        }

        return new RoborockTelemetry(
            state,
            status.BatteryPercent,
            trackRun ? runCounters?.Seconds : null,
            trackRun ? runCounters?.AreaM2 : null,
            NormalizeSuction(status.FanPowerCode),
            errorCode,
            state == "error" ? NormalizeError(errorCode) : null,
            observedAt) { CleaningFinished = status.InCleaningCode is null ? null : status.InCleaningCode == 0 };
    }

    private static string NormalizeState(int stateCode, int? errorCode)
    {
        if (errorCode is not null)
        {
            return "error";
        }

        return stateCode switch
        {
            2 or 3 or 4 or 7 or 13 => "idle",
            5 or 11 or 17 or 18 => "cleaning",
            6 or 15 => "returning",
            8 or 100 => "charging",
            9 or 12 => "error",
            10 => "paused",
            _ => "unknown",
        };
    }

    private static string? NormalizeSuction(int? code) => code switch
    {
        101 => "Silent",
        102 => "Standard",
        103 => "Medium",
        104 => "Turbo",
        105 => "Gentle",
        106 => "Auto",
        _ => null,
    };

    private static string NormalizeError(int? code) => code switch
    {
        1 => "Laser distance sensor error",
        2 => "Collision sensor error",
        3 => "Wheel suspended",
        4 => "Cliff sensor error",
        5 => "Main brush needs cleaning",
        6 => "Side brush needs cleaning",
        7 => "Main wheel stuck",
        8 => "Vacuum stuck",
        9 => "Dustbin missing",
        10 => "Filter needs cleaning",
        11 => "Magnetic barrier detected",
        12 => "Low battery",
        13 => "Charging fault",
        14 => "Battery fault",
        15 => "Wall sensor needs cleaning",
        16 => "Uneven surface detected",
        17 => "Side brush fault",
        18 => "Suction fan fault",
        19 => "Dock has no power",
        21 => "Laser distance sensor blocked",
        22 => "Charging contacts need cleaning",
        23 => "Dock unreachable",
        24 => "No-go zone or invisible wall detected",
        _ => "Vacuum error",
    };
}
