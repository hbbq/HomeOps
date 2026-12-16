using System.Globalization;

namespace HomeOps.Api.Operations;

internal sealed class MobileDevices
{
    private const string PrinterId = "snapmaker:u1";
    private const string PrinterName = "Snapmaker U1";
    private const string VacuumId = "roborock:s5";
    private const string VacuumName = "Roborock S5";
    private U1Telemetry? lastPrinter;
    private RoborockTelemetry? lastVacuum;
    private bool returningFromCleaning;

    internal IEnumerable<MobilePost> Observe(string key, OperationsSourceSnapshot sample, DateTimeOffset now,
        TimeSpan staleAfter)
    {
        if (sample is not
            {
                Status: "ready", Availability: "online", Freshness: "fresh", SuccessfulStaleRead: false,
                LastObservationAt: { } observedAt, LastSuccessAt: { } succeededAt
            } || succeededAt < observedAt || succeededAt > now || now - observedAt >= staleAfter)
            return [];

        return (key, sample.Data) switch
        {
            (U1OperationsSource.SourceKey, U1Telemetry printer) when printer.ObservedAt == observedAt =>
                ObservePrinter(printer, now, staleAfter),
            (RoborockOperationsSource.SourceKey, RoborockTelemetry vacuum) when vacuum.ObservedAt == observedAt =>
                ObserveVacuum(vacuum, staleAfter),
            _ => []
        };
    }

    private MobilePost[] ObservePrinter(U1Telemetry printer, DateTimeOffset now, TimeSpan staleAfter)
    {
        var observedAt = printer.ObservedAt;
        var previous = lastPrinter;
        if (observedAt <= previous?.ObservedAt)
            return [];
        lastPrinter = printer;

        if (PrinterActive(printer))
        {
            var detail = printer.State switch
            {
                "preparing" => "Preparing print",
                "printing" => "Printing model",
                "paused" => "Print paused",
                "finalizing" => "Finishing print",
                _ => "Waiting for print phase"
            };
            var preparing = printer.State == "preparing";
            var progress = preparing
                ? Percent(printer.PreparationProgress, 100)
                : Percent(printer.Estimates.ModelProgress?.Value, 99);
            var activity = printer.Activity ?? detail;
            if (printer.Layer is > 0 && printer.TotalLayers is > 0)
                activity = $"Layer {printer.Layer} of {printer.TotalLayers}";
            if (preparing && progress.HasValue && printer.PreparationProgressBasis is { } basis)
                activity = basis;
            var body = printer.JobName is { } name ? $"{name} · {activity}" : activity;
            var eta = printer.State is "preparing" or "printing" &&
                printer.Estimates.CompletionTime is { Scope: "job", Value: var finish } && finish > now
                ? finish : (DateTimeOffset?)null;

            return [new("condition", PrinterId, PrinterName, detail, body, observedAt,
                observedAt + staleAfter, progress, eta)];
        }

        if (!PrinterInactive(printer) || previous is not null && PrinterInactive(previous))
            return [];

        var resolve = Resolve(PrinterId, PrinterName, observedAt);
        if (printer is not { State: "completed", RunId: { } run, TerminalAt: { } finished } ||
            previous is null || !PrinterActive(previous) || previous.RunId != run ||
            finished <= previous.ObservedAt || finished > observedAt || now - finished >= staleAfter ||
            finished - previous.ObservedAt >= staleAfter)
            return [resolve];

        return [resolve, new("event", $"{PrinterId}:completed:{run}", PrinterName, $"{PrinterName} completed a print",
            printer.JobName is { } job ? $"Finished printing {job}." : "The print completed successfully.", finished)];
    }

    private MobilePost[] ObserveVacuum(RoborockTelemetry vacuum, TimeSpan staleAfter)
    {
        var observedAt = vacuum.ObservedAt;
        var previous = lastVacuum;
        if (observedAt <= previous?.ObservedAt)
            return [];
        lastVacuum = vacuum;

        var continuous = previous is not null && observedAt - previous.ObservedAt < staleAfter;
        var finishedReturn = continuous && returningFromCleaning &&
            previous is { State: "returning", CleaningSeconds: > 0, CleaningFinished: true };
        returningFromCleaning = continuous && vacuum.State == "returning" &&
            (previous!.State == "cleaning" || previous.State == "returning" && returningFromCleaning);

        if (VacuumActive(vacuum))
        {
            var detail = vacuum.State switch
            {
                "returning" => "Returning to dock",
                "paused" => "Cleaning paused",
                "error" => "Cleaning interrupted",
                _ => "Cleaning"
            };
            var body = FormattableString.Invariant($"Battery {vacuum.BatteryPercent}%");
            if (vacuum.CleanedAreaM2 is { } area)
                body = $"{CleanedArea(area)} · {body}";
            if (vacuum.Error is { } error)
                body = $"{error} · {body}";
            if (vacuum.CleaningSeconds is >= 60) body += $" · {vacuum.CleaningSeconds / 60} min";
            return [new("condition", VacuumId, VacuumName, detail, body, observedAt,
                observedAt + staleAfter)];
        }

        if (!VacuumInactive(vacuum) || previous is not null && VacuumInactive(previous))
            return [];

        var resolve = Resolve(VacuumId, VacuumName, observedAt);
        if (vacuum is not { State: "charging", CleaningFinished: true } || !finishedReturn)
            return [resolve];

        var dockedBody = previous!.CleanedAreaM2 is { } cleaned && cleaned > 0
            ? $"{CleanedArea(cleaned)} before docking." : "Back at the dock after cleaning.";
        var eventId = VacuumId + ":docked:" + observedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        return [resolve, new("event", eventId, VacuumName, $"{VacuumName} cleaning finished", dockedBody, observedAt)];
    }

    private static bool PrinterActive(U1Telemetry printer) =>
        printer.RunId is not null && printer.TerminalAt is null &&
        printer.State is "preparing" or "printing" or "paused" or "finalizing" or "unknown";

    private static bool PrinterInactive(U1Telemetry printer) =>
        printer.State is "idle" or "completed" or "cancelled" or "error";

    private static bool VacuumActive(RoborockTelemetry vacuum) =>
        vacuum.State == "cleaning" ||
        vacuum.CleaningSeconds is not null && vacuum.State is "returning" or "paused" or "error";

    private static bool VacuumInactive(RoborockTelemetry vacuum) =>
        vacuum.State is "idle" or "charging";

    private static MobilePost Resolve(string id, string source, DateTimeOffset observedAt) =>
        new("resolve", id, source, source, "", observedAt);

    private static int? Percent(double? fraction, int maximum) =>
        fraction is >= 0 and <= 1 ? Math.Min(maximum, (int)Math.Round(fraction.Value * 100)) : null;

    private static string CleanedArea(double area) => FormattableString.Invariant($"Cleaned {area:0.#} m²");
}
