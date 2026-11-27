namespace HomeOps.Api.Operations;

internal sealed class WindowsResourceWarnings
{
    private readonly Dictionary<string, Signal> observations = new(StringComparer.Ordinal);

    public List<OperationsEvent> Observe(DateTimeOffset now, int intervalSeconds, double? cpuPercent,
        double? memoryPercent, IReadOnlyList<WindowsDisk> disks)
    {
        var events = new List<OperationsEvent>();
        var maxGap = TimeSpan.FromSeconds(Math.Clamp(intervalSeconds, 1, 86_400) * 2.5);
        Check("cpu", "Hög CPU-belastning", cpuPercent, 95, 80, 5);
        Check("memory", "Hög minnesanvändning", memoryPercent, 95, 88, 3);
        foreach (var disk in disks)
        {
            Check($"disk:{disk.Name}", $"Lågt diskutrymme på {disk.Name}",
                disk.TotalBytes > 0 && disk.FreeBytes is { } free ? 100d * (1 - (double)free / disk.TotalBytes.Value) : null,
                97, 95, 3);
        }

        return events;

        void Check(string id, string description, double? value, double high, double low, int minutes)
        {
            var previous = observations.GetValueOrDefault(id);
            if (value is null)
            {
                if (previous is not null) observations[id] = previous with { CandidateSince = null };
                return;
            }

            var isHigh = value >= (previous?.High == true ? low : high);
            if (previous?.High == isHigh || previous is null && !isHigh)
            {
                observations[id] = new(isHigh, now, null);
                return;
            }

            var since = previous?.CandidateSince is { } pending && now >= previous.ObservedAt &&
                now - previous.ObservedAt <= maxGap ? pending : now;
            if (now - since < TimeSpan.FromMinutes(minutes))
            {
                observations[id] = new(previous?.High, now, since);
                return;
            }

            observations[id] = new(isHigh, now, null);
            if (previous?.High is not null)
            {
                var type = isHigh ? "resourceWarning" : "resourceRecovered";
                var text = isHigh ? $"{description}." : $"{description} återställd.";
                events.Add(new($"windows:{id}:{type}:{since.UtcTicks}", "windows", null, type, null, now,
                    isHigh ? "warning" : "info", text, "transition"));
            }
        }
    }

    private sealed record Signal(bool? High, DateTimeOffset ObservedAt, DateTimeOffset? CandidateSince);
}
