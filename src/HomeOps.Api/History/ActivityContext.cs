using System.Globalization;
using HomeOps.Api.Data;
using HomeOps.Api.Operations;

namespace HomeOps.Api.History;

internal static class ActivityContext
{
    internal static void MapActivityContext(this WebApplication app)
    {
        app.MapGet("/api/context/history", async (HttpContext http, HomeOpsDbContext db,
            ActivityRecorder recorder, TimeProvider clock, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (!OperationsCenterExtensions.IsDirectLocalRequest(http))
                return Results.StatusCode(403);
            var now = clock.GetUtcNow();
            if (!Window(http.Request.Query, now, out var start, out var end))
                return Results.BadRequest(new { error = "Use window=24h or 7d, since, or start and end with offsets. Maximum 31 days through now." });

            var activity = http.RequestServices.GetService<OperationsActivity>();
            var environment = await EnvironmentHistory.ReadAsync(db, start, end, ct);
            return Results.Ok(new
            {
                start, end, generatedAt = now,
                print = recorder.Read("print", start, end, now),
                cleaning = recorder.Read("cleaning", start, end, now),
                operations = Digital(activity?.History(now, start, end)),
                environment
            });
        }).WithSummary("Read local activity and environmental history").WithTags("History");
    }

    internal static bool Window(IQueryCollection query, DateTimeOffset now,
        out DateTimeOffset start, out DateTimeOffset end)
    {
        end = now;
        start = now.AddDays(-1);
        if (query.Count == 0) return true;
        if (query.Any(x => x.Value.Count != 1)) return false;
        if (query.Count == 1 && query.TryGetValue("window", out var window))
        {
            if (window == "7d") start = now.AddDays(-7);
            return window == "24h" || window == "7d";
        }
        if (query.Count == 1 && query.TryGetValue("since", out var since))
        {
            if (!Timestamp(since.ToString(), out start)) return false;
        }
        else if (query.Count != 2 || !Timestamp(query["start"].ToString(), out start) ||
            !Timestamp(query["end"].ToString(), out end)) return false;
        return start < end && end <= now && end - start <= TimeSpan.FromDays(31);
    }

    private static bool Timestamp(string value, out DateTimeOffset time)
    {
        time = default;
        return (value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-') &&
            DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out time);
    }

    internal static object Digital(OperationsEvent[]? events)
    {
        var counts = (events ?? []).Where(e => (e.Source, e.Type) is
            ("agentController", "implement_started" or "investigate_started" or "implementation_delivered"
                or "verification_failed" or "review_completed" or "investigate_completed") or
            ("services", "serviceRestarted" or "serviceStopped" or "serviceRecovered"))
            .GroupBy(e => new { e.Type, Evidence = e.Origin == "event" ? "confirmed" : "inferred" })
            .OrderBy(g => g.Key.Type)
            .Select(g => new { g.Key.Type, g.Key.Evidence, count = g.Count(),
                firstAt = g.Min(e => e.DisplayTime), lastAt = g.Max(e => e.DisplayTime) }).ToArray();
        return new { coverage = events is null ? "disabled" : counts.Length == 0 ? "missing" : "partial", counts };
    }

    private sealed record Transition(string Type, DateTimeOffset At, string Evidence, string TimeBasis);

    private static IEnumerable<Transition> Events(ActivityRun run)
    {
        yield return run.StartedAt is { } start
            ? new("started", start, "confirmed", "device")
            : new("started", run.FirstSeen, "inferred", "firstObserved");
        if (run.Returning is { } returning) yield return new("returning", returning, "confirmed", "observed");
        if (run.Docked is { } docked) yield return new("docked", docked, "confirmed", "observed");
        if (run.End is { } end)
            yield return new(run.Outcome!, end, run.InferredOutcome || run.Outcome == "incomplete" ? "inferred" : "confirmed",
                run.StartedAt.HasValue ? "device" : "observed");
    }

    internal static object Project(ActivityLog log, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now,
        StatePoint? lastRecordCheck = null)
    {
        bool Inside(DateTimeOffset t) => t >= start && t < end;
        var samples = log.Samples.Append(log.Latest).OfType<StatePoint>()
            .Where(s => Inside(s.At)).Distinct().ToArray();
        var runs = log.Runs.Where(r => (r.End ?? r.LastActive) >= now.AddDays(-180))
            .Where(r => (r.StartedAt ?? r.FirstSeen) < end &&
                ((r.End ?? r.LastActive) >= start || r.Docked >= start || r.Returning >= start))
            .Select(r => new
            {
                r.Id,
                events = Events(r).Where(e => Inside(e.At)).OrderBy(e => e.At).ToArray(),
                metrics = Inside(r.MetricsAt)
                    ? new { at = r.MetricsAt, r.DurationSeconds, r.FilamentMm, r.AreaM2 } : null,
                materialTypes = r.Types.Select(t => t.ToUpperInvariant()).Where(t => t is
                    "PLA" or "PLA+" or "PETG" or "ABS" or "ASA" or "TPU" or "PA" or "PC" or "PVA" or
                    "HIPS" or "PET" or "PLA-CF" or "PETG-CF" or "PA-CF").Distinct().Take(8).ToArray(),
                materialColors = r.Colors.Where(c => c.Length == 7 && c[0] == '#' &&
                    c.Skip(1).All(char.IsAsciiHexDigit)).Distinct().Take(8).ToArray()
            })
            .OrderBy(r => r.events.FirstOrDefault()?.At).ThenBy(r => r.Id).ToArray();
        var counts = runs.SelectMany(r => r.events).GroupBy(e => new { e.Type, e.Evidence })
            .Select(g => new { g.Key.Type, g.Key.Evidence, count = g.Count() }).ToArray();
        return new
        {
            coverage = samples.Length == 0 && runs.Length == 0 ? "missing" : "partial",
            lastRecordCheck,
            sampleCount = samples.Length,
            firstSampleAt = samples.FirstOrDefault()?.At, lastSampleAt = samples.LastOrDefault()?.At,
            inactiveSamples = samples.Count(p => p.State is "idle" or "docked"),
            lastInactiveAt = samples.LastOrDefault(p => p.State is "idle" or "docked")?.At,
            current = log.Latest is { } latest && now - latest.At <= TimeSpan.FromMinutes(2) ? latest : null,
            counts, runs
        };
    }
}
