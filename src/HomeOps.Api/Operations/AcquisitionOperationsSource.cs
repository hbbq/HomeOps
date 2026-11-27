using HomeOps.Api.Acquisition;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class AcquisitionOperationsSource(
    AcquisitionHealthMonitor health,
    IOptions<OperationsOptions> settings,
    IOptions<AcquisitionOptions> acquisitionSettings,
    IOptions<SmartThingsOptions> smartThings,
    IOptions<SmhiWeatherOptions> weather,
    TimeProvider clock) : IOperationsSource
{
    public string Key => "acquisition";
    public OperationsSourceOptions Options => settings.Value.Acquisition;

    public Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        AcquisitionIntegration[] integrations =
        [
            Create("smartThings", smartThings.Value.Enabled, health.Get("smartthings"),
                TimeSpan.FromSeconds(Math.Clamp(acquisitionSettings.Value.IntervalSeconds, 1, 86_400)), now),
            Create("smhi", weather.Value.Enabled, health.Get("smhi"),
                TimeSpan.FromMinutes(Math.Clamp(weather.Value.PollingIntervalMinutes, 1, 1440)), now)
        ];

        var signals = integrations.ToDictionary(integration => integration.Id, integration => integration.Status switch
        {
            "online" or "partial" => "online",
            "offline" => "offline",
            _ => "unknown"
        }, StringComparer.Ordinal);

        var changeKey = string.Join('|', integrations.Select(x => $"{x.Id}:{x.Status}:{x.Fault}"));
        return Task.FromResult(new OperationsReading(new AcquisitionOperationsData(integrations), now, changeKey,
            HealthSignals: signals));
    }

    private static AcquisitionIntegration Create(string id, bool enabled, AcquisitionHealth? source,
        TimeSpan interval, DateTimeOffset now)
    {
        if (!enabled || source is null)
        {
            return new AcquisitionIntegration(id, enabled ? "unknown" : "disabled",
                null, null, null, null, null, null, null);
        }

        // A long gap gives no evidence that the source itself is unreachable.
        var overdue = now - source.LastAttemptAt > interval * 3 + TimeSpan.FromMinutes(2);
        return new AcquisitionIntegration(id, overdue ? "unknown" : source.Status, source.LastAttemptAt,
            source.LastContactAt, source.LastSuccessfulCycleAt, source.LastObservationAt,
            overdue ? "cycle-overdue" : source.Fault, source.MissingCount, source.FailedCount) { FreshFor = interval * 3 + TimeSpan.FromMinutes(2) };
    }
}

internal sealed record AcquisitionOperationsData(IReadOnlyList<AcquisitionIntegration> Integrations);

internal sealed record AcquisitionIntegration(
    string Id,
    string Status,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastContactAt,
    DateTimeOffset? LastSuccessfulCycleAt,
    DateTimeOffset? LastObservationAt,
    string? Fault,
    int? MissingCount,
    int? FailedCount)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal TimeSpan? FreshFor { get; init; }
}
