namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayControllerOptions
{
    internal const string Section = PhysicalDisplayOptions.Section + ":Controller";

    public bool Enabled { get; set; }
    public string? PythonPath { get; set; }
    public string? ReceiverId { get; set; }
    public string? ReceiverName { get; set; }

    internal bool IsValid() =>
        PythonPath is { Length: > 0 } path && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        Guid.TryParseExact(ReceiverId, "D", out var id) && id != Guid.Empty &&
        ReceiverName is { Length: > 0 and <= 100 } name && name.Trim().Length == name.Length && !name.Any(char.IsControl);
}
