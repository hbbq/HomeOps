using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using HomeOps.Api.SmartThingsAuth;

namespace HomeOps.Api.Acquisition;

internal interface ITrackedMeasurementSource : IMeasurementSource
{
    string SourceId { get; }
    Task<AcquisitionReadResult> ReadTrackedAsync(CancellationToken cancellationToken);
}

internal sealed record AcquisitionReadResult(
    IReadOnlyCollection<MeasurementSample> Samples,
    DateTimeOffset? ContactAt = null,
    IReadOnlySet<string>? ListedDevices = null,
    IReadOnlySet<string>? ReadDevices = null,
    IReadOnlySet<string>? ReadPoints = null,
    int MissingCount = 0,
    int FailedCount = 0,
    string? Fault = null)
{
    public static string Failure(Exception error) => error switch
    {
        SmartThingsAuthorizationRequiredException => "authorization",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized }
            => "authorization",
        JsonException or InvalidDataException => "invalid-response",
        _ => "upstream-unavailable"
    };

    public static string? CombineFaults(IEnumerable<string?> faults, int missingCount)
    {
        var relevant = faults.OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (relevant.Contains("authorization")) return "authorization";
        if (relevant.Contains("upstream-unavailable")) return "upstream-unavailable";
        if (relevant.Contains("invalid-response")) return "invalid-response";
        return missingCount > 0 ? "missing-data" : null;
    }
}

public sealed class AcquisitionHealthMonitor
{
    private readonly ConcurrentDictionary<string, AcquisitionHealth> _sources = new(StringComparer.Ordinal);

    internal AcquisitionHealth? Get(string source) => _sources.GetValueOrDefault(source);

    internal void StreamUpdate(SmartThingsStreamDiagnostics state, SmartThingsStreamEvent item)
    {
        var previous = Get("smartthings");
        var observations = previous?.Observations.ToDictionary() ?? new Dictionary<MeasurementIdentity, PointConfirmation>();
        // A live stream never supplies a snapshot. Preserve the last known confirmations
        // but require each point to report again after a gap before calling it current.
        var returned = state.Connected && previous != null ? previous.Returned.ToHashSet() : [];
        if (item.Kind == "stored")
        {
            var key = new MeasurementIdentity(item.DeviceId!.Value.ToString(), item.PointKey!);
            observations[key] = new(item.At, item.ReportedAt, item.Value!.Value);
            returned.Add(key);
        }
        var fault = state.Fault ?? (state.StorageFailureSince.HasValue ? "storage" : null);
        _sources["smartthings"] = new AcquisitionHealth(
            !state.Connected ? "offline" : fault == null ? "online" : "partial",
            item.At, state.Connected ? item.At : previous?.LastContactAt,
            state.LastMeasurementAt, item.Kind == "stored" ? item.ReportedAt ?? item.At : previous?.LastObservationAt,
            fault, 0, fault is null ? 0 : 1, observations, returned, null, null, null) { Streaming = true };
    }

    internal void Record(string source, DateTimeOffset attemptedAt, DateTimeOffset completedAt,
        AcquisitionReadResult result, bool persisted)
    {
        var previous = Get(source);
        var expiry = completedAt.AddDays(-7);
        var observations = previous?.Observations
            .Where(entry => entry.Value.ConfirmedAt >= expiry)
            .ToDictionary() ?? new Dictionary<MeasurementIdentity, PointConfirmation>();
        var returned = new HashSet<MeasurementIdentity>();
        DateTimeOffset? lastObservation = previous?.LastObservationAt;
        foreach (var sample in result.Samples)
        {
            if (sample.ConfirmedAt is not { } confirmedAt)
            {
                continue;
            }

            var identity = new MeasurementIdentity(sample.DeviceId, sample.PointKey);
            var sourceTime = sample.ProviderReportedAt is { } reported && reported <= confirmedAt.AddMinutes(2)
                ? reported : (DateTimeOffset?)null;
            observations[identity] = new PointConfirmation(confirmedAt, sourceTime, sample.Value);
            returned.Add(identity);
            if (sourceTime is { } time && (lastObservation is null || time > lastObservation))
            {
                lastObservation = time;
            }
        }

        var fault = result.Fault ?? (!persisted ? "storage" : null);
        var status = result.ContactAt is null ? "offline" : fault is null ? "online" : "partial";
        var success = result.ContactAt is not null && fault is null ? completedAt : previous?.LastSuccessfulCycleAt;
        _sources[source] = new AcquisitionHealth(status, attemptedAt, result.ContactAt ?? previous?.LastContactAt,
            success, lastObservation, fault, result.MissingCount, result.FailedCount,
            observations, returned, result.ListedDevices, result.ReadDevices, result.ReadPoints);
    }
}

internal readonly record struct MeasurementIdentity(string DeviceId, string PointKey);

internal sealed record PointConfirmation(DateTimeOffset ConfirmedAt, DateTimeOffset? SourceReportedAt, decimal Value);

internal sealed record AcquisitionHealth(
    string Status,
    DateTimeOffset LastAttemptAt,
    DateTimeOffset? LastContactAt,
    DateTimeOffset? LastSuccessfulCycleAt,
    DateTimeOffset? LastObservationAt,
    string? Fault,
    int MissingCount,
    int FailedCount,
    IReadOnlyDictionary<MeasurementIdentity, PointConfirmation> Observations,
    IReadOnlySet<MeasurementIdentity> Returned,
    IReadOnlySet<string>? ListedDevices,
    IReadOnlySet<string>? ReadDevices,
    IReadOnlySet<string>? ReadPoints)
{
    internal bool Streaming { get; init; }
}
