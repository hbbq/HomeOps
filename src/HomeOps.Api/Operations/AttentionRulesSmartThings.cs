using System.Globalization;
using HomeOps.Api.Acquisition;

namespace HomeOps.Api.Operations;

internal static partial class AttentionRules
{
    private const string SmartThingsDisconnected = "smartThingsDisconnected";
    private const string SmartThingsAuthentication = "smartThingsAuthentication";
    private const string SmartThingsSilent = "smartThingsSilent";
    private const string SmartThingsQuietDevice = "smartThingsQuietDevice";
    private const string SmartThingsParser = "smartThingsParser";
    private const string SmartThingsMapping = "smartThingsMapping";
    private const string SmartThingsStorage = "smartThingsStorage";
    private static readonly string[] SmartThingsRules = [SmartThingsDisconnected, SmartThingsAuthentication,
        SmartThingsSilent, SmartThingsQuietDevice, SmartThingsParser, SmartThingsMapping, SmartThingsStorage];

    internal static bool IsSmartThingsStreamRule(string rule) => SmartThingsRules.Contains(rule, StringComparer.Ordinal);

    private sealed partial class Batch
    {
        public void SmartThingsStream(SmartThingsStreamDiagnostics? stream)
        {
            if (stream is null)
            {
                foreach (var rule in SmartThingsRules)
                    Add(rule, "*", "", "good", samples: 1);
                return;
            }

            var policy = options as AcquisitionOperationsOptions ?? new();
            var auth = Since(stream.AuthenticationFailureSince, policy.StreamAuthenticationFailureMinutes,
                stream.Connected ? "good" : "unknown");
            var disconnect = stream.Connected || auth == "bad" ? "good" :
                Since(stream.DisconnectedSince ?? stream.StartedAt, policy.StreamDisconnectMinutes);
            StreamRule(SmartThingsDisconnected, "SmartThings local stream disconnected", disconnect, "error");
            StreamRule(SmartThingsAuthentication, "SmartThings local authentication failed", auth, "error");

            var silence = stream.Connected
                ? Since(stream.LastMeasurementAt ?? stream.StartedAt, policy.StreamSilenceMinutes,
                    stream.LastMeasurementAt.HasValue ? "good" : "unknown") : "unknown";
            StreamRule(SmartThingsSilent, "SmartThings local stream received no measurements", silence);
            StreamRule(SmartThingsParser, "SmartThings local stream could not parse events",
                Fault(stream.ParserFailureSince, policy.StreamFaultMinutes));
            StreamRule(SmartThingsMapping, "SmartThings local stream could not map measurements",
                Fault(stream.MappingFailureSince, policy.StreamFaultMinutes));
            StreamRule(SmartThingsStorage, "SmartThings local stream could not store measurements",
                Fault(stream.StorageFailureSince, policy.StreamFaultMinutes), "error");

            // Confirm per-device gaps only when the stream itself is delivering measurements.
            var deviceCoverage = stream.Connected && silence == "good" && stream.LastMeasurementAt.HasValue;
            Add(SmartThingsQuietDevice, "*", "", deviceCoverage ? "good" : "unknown", samples: 1);
            foreach (var device in stream.Devices.Where(device => device.Expected))
            {
                var id = device.DeviceId.ToString(CultureInfo.InvariantCulture);
                // A restart without receipt history is not evidence that an open episode recovered.
                var signal = !deviceCoverage ? "unknown" : device.Quiet ? "bad" :
                    device.LastMeasurementAt.HasValue ? "good" : "hold";
                Add(SmartThingsQuietDevice, id, "No recent SmartThings measurements", signal,
                    project: string.IsNullOrWhiteSpace(device.DeviceName) ? "SmartThings sensor" : device.DeviceName,
                    samples: 1);
                Rows[^1] = Rows[^1] with { QuietDevice = new(device.LastMeasurementAt, device.LastChangeAt, device.Battery) };
            }

            string Fault(DateTimeOffset? since, int minutes) => Since(since, minutes, stream.Connected ? "good" : "unknown");

            string Since(DateTimeOffset? since, int minutes, string pending = "good") =>
                since is not { } marker ? pending : marker > now ? "unknown" :
                now - marker >= TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 1440)) ? "bad" : pending;

            void StreamRule(string rule, string text, string signal, string severity = "warning") =>
                Add(rule, "stream", text, signal, project: "SmartThings", severity: severity, samples: 1);
        }
    }
}
