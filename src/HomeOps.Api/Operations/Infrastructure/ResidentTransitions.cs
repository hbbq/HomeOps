namespace HomeOps.Api.Operations;

internal sealed class ResidentTransitions
{
    private readonly Dictionary<(string InstanceId, string Field), Observation> _states = new();
    private readonly Dictionary<string, string> _knownInstances = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastTimestamp;

    public IReadOnlyList<OperationsEvent> Observe(ResidentData data, DateTimeOffset observedAt, DateTimeOffset now)
    {
        if (_lastTimestamp >= observedAt)
        {
            return [];
        }

        var hasBaseline = _lastTimestamp is not null;
        _lastTimestamp = observedAt;
        var events = new List<OperationsEvent>();
        var present = data.Instances.Select(instance => instance.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in _knownInstances.Where(item => !present.Contains(item.Key)).ToArray())
        {
            Track(missing.Key, missing.Value, "enabled", "disabled", observedAt, now, events);
            if (_states[(missing.Key, "enabled")].Stable == "disabled")
            {
                _knownInstances.Remove(missing.Key);
                _states.Remove((missing.Key, "enabled"));
                _states.Remove((missing.Key, "health"));
            }
        }

        foreach (var instance in data.Instances)
        {
            if (_knownInstances.TryAdd(instance.Id, instance.Name) && hasBaseline)
            {
                _states[(instance.Id, "enabled")] = new("disabled", null);
            }

            Track(instance.Id, instance.Name, "enabled", instance.Enabled ? "enabled" : "disabled",
                observedAt, now, events);
            if (!instance.Enabled)
            {
                _states.Remove((instance.Id, "health"));
            }
            else if (data.RuntimeStatus != "stopped")
            {
                Track(instance.Id, instance.Name, "health", instance.Health is "degraded" or "failed" ? "unhealthy"
                    : instance.Health == "healthy" ? "healthy" : null, observedAt, now, events);
            }
        }

        return events;
    }

    public void Interrupt()
    {
        foreach (var key in _states.Keys.ToArray())
        {
            _states[key] = _states[key] with { Pending = null };
        }
    }

    private void Track(string id, string name, string field, string? value, DateTimeOffset observedAt,
        DateTimeOffset now, List<OperationsEvent> events)
    {
        var key = (id, field);
        if (!_states.TryGetValue(key, out var previous))
        {
            if (value is not null)
            {
                _states[key] = new(value, null);
            }
            return;
        }

        if (value is null || value == previous.Stable)
        {
            _states[key] = previous with { Pending = null };
            return;
        }

        if (previous.Pending != value)
        {
            _states[key] = previous with { Pending = value };
            return;
        }

        _states[key] = new(value, null);
        var (type, message, severity) = value switch
        {
            "enabled" => ("instanceEnabled", "aktiverades.", "info"),
            "disabled" => ("instanceDisabled", "avaktiverades.", "info"),
            "unhealthy" => ("instanceUnhealthy", "visar ett varaktigt fel.", "warning"),
            _ => ("instanceRecovered", "återhämtade sig.", "info")
        };
        events.Add(new($"resident:{id}:{type}:{observedAt.UtcTicks}", "resident", id, type,
            null, now, severity, $"{name} {message}", "transition"));
    }

    private sealed record Observation(string Stable, string? Pending);
}
