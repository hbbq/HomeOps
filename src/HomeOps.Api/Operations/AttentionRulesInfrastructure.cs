using System.Globalization;

namespace HomeOps.Api.Operations;

internal static partial class AttentionRules
{
    private sealed partial class Batch
    {
        public void Home(HomeOperationsData home)
        {
            foreach (var point in home.OverviewMeasurements)
            {
                var entity = point.PointId.ToString(CultureInfo.InvariantCulture);
                var confirmed = point.LastConfirmedAt ?? point.ObservedAt;
                if (point.Kind == "battery")
                {
                    var known = !point.Stale && point.ObservationStatus is "confirmed";
                    Add("battery", entity, $"Lågt sensorbatteri · {point.Value:G29} %",
                        known ? Below((double)point.Value, Policy.Battery) : "unknown", point.DeviceName,
                        coverage: known ? "fresh" : point.Stale ? "stale" : "unevaluable",
                        marker: known ? confirmed : point.AcquisitionAttemptAt ?? confirmed);
                }
                else if (point.Kind == "temperature")
                {
                    var bad = point.Stale || point.ObservationStatus is "failed" or "missing";
                    var marker = bad ? point.AcquisitionAttemptAt : confirmed;
                    var awaitingStream = point.ObservationStatus is "awaiting-event" or "stream-disconnected";
                    Add("sensor", entity, "Temperaturvärde saknas eller är inaktuellt",
                        awaitingStream || marker == null || !bad && point.ObservationStatus != "confirmed" ? "unknown" : Flag(bad),
                        point.DeviceName, marker: marker, coverage: bad && !awaitingStream ? "limited" : null);
                }
            }
        }

        public void Acquisition(AcquisitionOperationsData acquisition)
        {
            foreach (var row in acquisition.Integrations)
            {
                var signal = (row.Id, acquisition.Stream, row.Status) switch
                {
                    ("smartThings", not null, _) => "good",
                    (_, _, "offline" or "partial") => "bad",
                    (_, _, "online") => "good", (_, _, "disabled") => "na", _ => "unknown"
                };
                Add("acquisition", row.Id, "Insamling ofullständig", signal, row.Id,
                    marker: row.Id == "smartThings" && acquisition.Stream is not null ? entry.LastObservationAt : row.LastAttemptAt,
                    coverage: signal == "bad" ? "limited" : null, freshFor: row.FreshFor);
            }
            SmartThingsStream(acquisition.Stream);
        }

        public void Warnings(SmhiWarningsData data)
        {
            Add("smhi", "*", "", data.GeographicCoverageComplete ? "good" : "unknown",
                coverage: data.GeographicCoverageComplete ? "fresh" : "limited", marker: data.RetrievedAt, samples: 1);
            foreach (var warning in data.Warnings)
            {
                if (warning.PublishedAt > now) continue;
                Add("smhi", warning.Id, $"{warning.LevelLabel} · {warning.Title}",
                    Flag(warning.EndsAt == null || warning.EndsAt > now), warning.Area,
                    severity: warning.Level == "RED" ? "error" : "warning", samples: 1,
                    marker: data.RetrievedAt, sourceTime: warning.PublishedAt);
            }
        }

        public void Services(BqServicesData data)
        {
            foreach (var service in data.Services)
            {
                var stopped = service.Running == false && service.Expected == "running";
                var management = service.Running == true &&
                    (service.Management is "unmanaged" or "orphaned" || service.UnmanagedCount > 0);
                var unready = service.Running == true && service.Readiness == "unready";
                var verified = service.Running switch
                {
                    false => service.Expected == "stopped",
                    true => service.Readiness is "notApplicable" or "ready" && service.Management == "managed",
                    _ => false
                };
                var signal = stopped || management || unready ? "bad" : verified ? "good" : "unknown";
                var text = stopped ? "Oväntat stoppad" : management ? "Kör utanför BQ-hantering" : "Readiness-fel";
                Add("service", service.Name, text, signal, service.Name,
                    severity: stopped || unready ? "error" : "warning");
            }
        }

        public void Internet(InternetData internet)
        {
            var raw = InternetOperationsSource.Classify(internet.Checks);
            var settings = options as InternetOperationsOptions;
            var samples = raw == "online" ? settings?.RecoverySamples ?? 2 : settings?.UnhealthySamples ?? 3;
            Add("internet", "connectivity", "Bekräftat brett avbrott",
                raw switch { "outage" => "bad", "online" => "good", _ => "unknown" },
                coverage: raw is "partial" or "dnsProblem" ? "limited" : null, severity: "error",
                samples: Math.Clamp(samples, 1, 10));
        }

        public void Windows(WindowsData data)
        {
            Resource("cpu", "cpu", data.CpuPercent, null, "Hög CPU-belastning", Policy.Cpu);
            Resource("memory", "memory", data.MemoryTotalBytes > 0 && data.MemoryUsedBytes is { } used
                ? 100d * used / data.MemoryTotalBytes.Value : null, null, "Hög RAM-användning", Policy.Memory);
            foreach (var disk in data.Disks)
            {
                var usedPercent = disk.FreeBytes is { } free && disk.TotalBytes is > 0
                    ? 100d * (1 - (double)free / disk.TotalBytes.Value) : (double?)null;
                Resource("disk", disk.Name, usedPercent, disk.Name, "Kritiskt lågt diskutrymme", Policy.Disk);
            }
        }

        private void Resource(string rule, string entity, double? value, string? project, string text, Limits limits)
        {
            var signal = value is null || !double.IsFinite(value.Value) ? "unknown" :
                value >= limits.Alarm ? "bad" : value >= limits.Recover ? "hold" : "good";
            Add(rule, entity, text, signal, project, severity: rule == "disk" ? "error" : "warning",
                duration: TimeSpan.FromMinutes(limits.Minutes), gap: TimeSpan.FromSeconds(45));
        }

        public void Resident(ResidentData resident)
        {
            var stopped = resident.RuntimeStatus == "stopped" && resident.EnabledCount > 0;
            Add("runtime", "runtime", "Runtime stoppad trots aktiverade instanser",
                resident.RuntimeStatus is "ready" or "stopped" or "degraded" ? Flag(stopped) : "unknown", severity: "error");
            foreach (var instance in resident.Instances)
            {
                var applicable = instance.Enabled && !stopped;
                var health = !applicable ? "na" : !instance.Running || instance.Health is "degraded" or "failed" ? "bad"
                    : instance.Health == "healthy" ? "good" : "unknown";
                Add("residentHealth", instance.Id, !instance.Running ? "Aktiverad instans saknar worker" : "Instanshälsa försämrad",
                    health, instance.Name);
                var wakes = !applicable ? "na" : instance.FailedWakesSevenDays == null ? "unknown" :
                    instance.FailedWakesSevenDays < Policy.ResidentFailedWakes ? "good" :
                    instance.LastWakeAt == null ? "unknown" :
                    Flag(instance.LastSuccessfulWakeAt == null || instance.LastSuccessfulWakeAt < instance.LastWakeAt);
                Add("residentWakes", instance.Id, "Återkommande misslyckade wakes", wakes, instance.Name);
            }
            foreach (var connector in resident.Connectors)
            {
                var applicable = !stopped && connector.Monitoring && (connector.InstanceId == null ||
                    resident.Instances.Any(i => i.Enabled && i.Id == connector.InstanceId));
                var signal = !applicable ? "na" : connector.CheckedAt == null ? "unknown" :
                    connector.Status switch { "failed" => "bad", "ready" => "good", _ => "unknown" };
                Add("residentConnector", $"{connector.InstanceId}/{connector.Id}", $"Integrationsfel · {connector.Id}",
                    signal, connector.InstanceId, marker: applicable ? connector.CheckedAt : entry.LastObservationAt);
            }
        }

        private static string Below(double value, Limits limit) =>
            value <= limit.Alarm ? "bad" : value < limit.Recover ? "hold" : "good";
    }
}
