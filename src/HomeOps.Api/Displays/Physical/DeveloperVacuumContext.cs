using HomeOps.Api.Operations;

namespace HomeOps.Api.Displays.Physical;

internal static class DeveloperVacuumContext
{
    internal static ContextualPanel? Project(OperationsSnapshot snapshot)
    {
        if (snapshot.Sources.GetValueOrDefault(RoborockOperationsSource.SourceKey) is not
                { Data: RoborockTelemetry vacuum } source ||
            source.Status is "disabled" or "notConfigured" ||
            vacuum.State is not ("cleaning" or "returning" or "paused" or "error"))
            return null;

        return ContextualPanel.Lease("roborock-s5", vacuum.State == "error" ? 100 : 50, snapshot.ServerTime,
            vacuum.ObservedAt, source.Freshness == "fresh" && source.Availability == "online",
            vacuum.ObservedAt.AddSeconds(35), new
            {
                vacuum.State, vacuum.BatteryPercent, vacuum.CleaningSeconds, vacuum.CleanedAreaM2,
                vacuum.SuctionMode, vacuum.ErrorCode, vacuum.Error, vacuum.ObservedAt, vacuum.Map
            });
    }
}
