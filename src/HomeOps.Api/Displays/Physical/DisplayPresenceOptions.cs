using System.Text.RegularExpressions;

namespace HomeOps.Api.Displays.Physical;

internal sealed partial class DisplayPresenceOptions
{
    internal const string Section = PhysicalDisplayOptions.Section + ":Presence";
    internal const string Auto = "auto";
    internal const string AlwaysOn = "always-on";
    internal const string AlwaysOff = "always-off";

    public bool Enabled { get; set; }
    public string SensorDeviceId { get; set; } = "";
    public string SensorPointKey { get; set; } = "";
    public int OffDelaySeconds { get; set; } = 1800;
    public int SensorStaleAfterSeconds { get; set; } = 120;
    public string Mode { get; set; } = Auto;

    internal bool IsValid() =>
        Guid.TryParseExact(SensorDeviceId, "D", out var sensorId) && sensorId != Guid.Empty &&
        IsMotionPoint(SensorPointKey) && OffDelaySeconds is >= 1 and <= 86_400 &&
        SensorStaleAfterSeconds is >= 1 and <= 600 && NormalizeMode(Mode) is not null;

    internal static bool IsMotionPoint(string? key) => key is not null && MotionPointPattern().IsMatch(key);

    internal static string? NormalizeMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        Auto => Auto,
        AlwaysOn => AlwaysOn,
        AlwaysOff => AlwaysOff,
        _ => null
    };

    [GeneratedRegex(@"\A[a-zA-Z0-9._-]{1,80}/motionSensor/motion\z", RegexOptions.CultureInvariant)]
    private static partial Regex MotionPointPattern();
}
