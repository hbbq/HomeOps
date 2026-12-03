using HomeOps.Api.Operations;

namespace HomeOps.Api.Displays.Physical;

internal static class DeveloperPrinterContext
{
    internal static ContextualPanel? Project(OperationsSnapshot snapshot)
    {
        if (snapshot.Sources.GetValueOrDefault(U1OperationsSource.SourceKey) is not { Data: U1Telemetry printer } source ||
            source.Status is "disabled" or "notConfigured" || printer.RunId is null ||
            printer.ConsecutiveActiveObservations < 2)
            return null;

        var terminal = printer.State is "completed" or "cancelled" or "error";
        if (terminal ? printer.TerminalAt is null :
            printer.State is not ("preparing" or "printing" or "paused" or "finalizing" or "unknown"))
            return null;

        var visibleUntil = terminal ? printer.TerminalAt?.AddSeconds(printer.State == "error" ? 180 : 90) : null;
        return ContextualPanel.Lease("snapmaker-u1", printer.State == "error" ? 100 : 50, snapshot.ServerTime,
            printer.ObservedAt, source.Freshness == "fresh" && source.Availability == "online", visibleUntil,
            new
            {
                printer.State, printer.RunId, printer.JobName, printer.ObservedAt, printer.TerminalAt,
                printer.Activity, printer.PreparationProgress, printer.PreparationProgressBasis,
                printer.SelectedCalibration, printer.ObservedFlowCalibrationHeads,
                printer.Layer, printer.TotalLayers, printer.Tools, printer.Bed,
                printer.Warnings, printer.ThumbnailUrl, printer.Estimates
            });
    }

    internal static string? ThumbnailToken(string target)
    {
        if (!target.StartsWith(U1ThumbnailCache.PathPrefix, StringComparison.Ordinal))
            return null;
        var token = target[U1ThumbnailCache.PathPrefix.Length..];
        return RenderHeartbeat.IsId(token) ? token : null;
    }
}
