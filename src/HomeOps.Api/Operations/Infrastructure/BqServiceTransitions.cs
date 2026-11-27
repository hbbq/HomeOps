using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class BqServiceTransitions
{
    private readonly Dictionary<string, ServiceBaseline> baselines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> pending = new(StringComparer.Ordinal);
    private bool loaded;
    private bool dirty;
    private DateTimeOffset? retryAt;

    internal void Load(string? path, DateTimeOffset now)
    {
        if (loaded)
        {
            return;
        }
        loaded = true;
        if (path is null)
        {
            return;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length <= 1024 * 1024 &&
                JsonSerializer.Deserialize<StoredServices>(stream) is { Version: 1, Services: { } stored })
            {
                foreach (var (key, state) in stored.Take(128))
                {
                    if (state is not null &&
                        (state.Root is null || state.Root.Pid > 0 && state.Root.StartedAt <= now) &&
                        (state.Stable is null or "ready" or "stopped" or "unready" or "orphaned") &&
                        state.LatestRestartAt.GetValueOrDefault() <= now)
                    {
                        baselines[key] = state;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Loss of the checkpoint only resets observation history.
        }
    }

    internal void KeepServices(IEnumerable<string> names)
    {
        var active = names.ToHashSet(StringComparer.Ordinal);
        foreach (var removed in baselines.Keys.Where(name => !active.Contains(name)).ToArray())
        {
            baselines.Remove(removed);
            pending.Remove(removed);
            dirty = true;
        }
    }

    internal BqServiceStatus Observe(BqServiceStatus service, int? rootPid, DateTimeOffset now,
        List<OperationsEvent> events)
    {
        var baseline = baselines.GetValueOrDefault(service.Name) ?? new ServiceBaseline(null, null, null);
        var next = baseline;
        if (rootPid is { } pid && service.ProcessStartedAt is { } start && start <= now)
        {
            var identity = new RootIdentity(pid, start);
            if (baseline.Root is { } old && old != identity && identity.StartedAt > old.StartedAt)
            {
                next = next with { LatestRestartAt = start };
                events.Add(new($"bq:{service.Name}:restart:{start.UtcTicks}", "services", service.Name,
                    "serviceRestarted", start, now, "info", $"Tjänsten {service.Name} startades om.", "event"));
            }
            next = next with { Root = identity };
        }

        var health = Health(service);
        if (health is null or "ignored" || health == next.Stable)
        {
            pending.Remove(service.Name);
            if (health == "ignored")
            {
                next = next with { Stable = null };
            }
        }
        else if (next.Stable is null)
        {
            next = next with { Stable = health };
        }
        else if (pending.GetValueOrDefault(service.Name) != health)
        {
            pending[service.Name] = health;
        }
        else
        {
            pending.Remove(service.Name);
            next = next with { Stable = health };
            var (type, message, severity) = health switch
            {
                "ready" => ("serviceRecovered", $"Tjänsten {service.Name} återhämtade sig.", "info"),
                "stopped" => ("serviceStopped", $"Tjänsten {service.Name} kör inte trots förväntad drift.", "warning"),
                "orphaned" => ("serviceParentExited", $"Tjänsten {service.Name} har kvar processer efter att startprocessen avslutades.", "warning"),
                _ => ("serviceReadinessLost", $"Tjänsten {service.Name} tappade readiness.", "warning")
            };
            events.Add(new($"bq:{service.Name}:{type}:{now.UtcTicks}", "services", service.Name,
                type, null, now, severity, message, "transition"));
        }

        if (baseline != next)
        {
            baselines[service.Name] = next;
            dirty = true;
        }
        return service with { LatestRestartAt = next.LatestRestartAt };
    }

    internal void Save(string? path, DateTimeOffset now)
    {
        if (path is null || !dirty || retryAt > now)
        {
            return;
        }

        var temporary = path + ".new";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new StoredServices(1, baselines));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            retryAt = null;
            dirty = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            retryAt = now.AddMinutes(2);
        }
    }

    private static string? Health(BqServiceStatus service)
    {
        if (service.Expected == "stopped")
        {
            return "ignored";
        }
        if (service.Running == false)
        {
            return service.Expected == "running" ? "stopped" : "ignored";
        }
        if (service.Management == "orphaned")
        {
            return "orphaned";
        }
        if (service.Management != "managed" || service.Running != true)
        {
            return null;
        }
        return service.Readiness switch
        {
            "ready" or "notApplicable" => "ready",
            "unready" => "unready",
            _ => null
        };
    }

    private sealed record RootIdentity(int Pid, DateTimeOffset StartedAt);
    private sealed record ServiceBaseline(RootIdentity? Root, DateTimeOffset? LatestRestartAt, string? Stable);
    private sealed record StoredServices(int Version, Dictionary<string, ServiceBaseline> Services);
}