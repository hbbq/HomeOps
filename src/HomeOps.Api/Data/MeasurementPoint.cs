namespace HomeOps.Api.Data;

public sealed class MeasurementPoint
{
    public int Id { get; set; }
    public int DeviceId { get; set; }
    public required string Key { get; set; }
    public required string Name { get; set; }
    public required string Kind { get; set; }
    public string? Unit { get; set; }
    public DateTimeOffset? LastOpened { get; set; }
    public DateTimeOffset? LastClosed { get; set; }
    public DateTimeOffset? LocalReceivedAt { get; set; }
    public DateTimeOffset? LocalReportedAt { get; set; }
    public Device Device { get; set; } = null!;
    public ICollection<Measurement> Measurements { get; set; } = [];
    public ICollection<ExposedMeasurement> ExposedMeasurements { get; set; } = [];
    public MotionHold? MotionHold { get; set; }
}
