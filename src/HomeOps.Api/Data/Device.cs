namespace HomeOps.Api.Data;

public sealed class Device
{
    public int Id { get; set; }
    public required string Source { get; set; }
    public required string SourceDeviceId { get; set; }
    public required string Name { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset? LocalMonitoringSince { get; set; }
    public DateTimeOffset? ContactHistoryCheckedAt { get; set; }
    public DateTimeOffset? ContactHistoryScanStartedAt { get; set; }
    public string? ContactHistoryNextPage { get; set; }
    public string? MobileTelemetryJson { get; set; }
    public ICollection<MeasurementPoint> MeasurementPoints { get; set; } = [];
}
