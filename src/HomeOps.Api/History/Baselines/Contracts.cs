namespace HomeOps.Api.History.Baselines;

internal sealed record Block(DateTimeOffset Start, DateTimeOffset End, double? Value, double Weight,
    int Slots, int ExpectedSlots, string? Exclusion = null, double[]? Values = null, DateTimeOffset[]? Times = null);
internal sealed record Reference(string Type, Block[] Blocks, int Possible, string Confidence, string[] Reasons);
internal sealed record Change(string Period, double Delta);
internal sealed record Input(string Metric, string Unit, string Window, DateTimeOffset? Start, DateTimeOffset? End,
    double? Observed, string Status, Reference Reference, Change? Trend = null, Change? Shift = null,
    DateTimeOffset? Watermark = null, Block[]? Alternatives = null, string? Revision = null);

// Source-native totals are integral tokens, commits or milliseconds of tracked time.
internal sealed record UsageWindow(long Amount, int Sessions, string? Exclusion = null);
internal sealed record UsageSnapshot(DateTimeOffset? Earliest, DateTimeOffset? Watermark, string Revision,
    string[] Reasons, Func<DateTimeOffset, DateTimeOffset, UsageWindow> Read);
