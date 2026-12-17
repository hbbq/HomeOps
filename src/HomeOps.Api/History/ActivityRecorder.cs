using System.Text.Json;

namespace HomeOps.Api.History;

internal sealed record ActivitySample(string Kind, DateTimeOffset ObservedAt, string State,
    double? DurationSeconds = null, double? AreaM2 = null, string? LocalName = null,
    string[]? MaterialTypes = null, string[]? MaterialColors = null, double? FilamentMm = null,
    bool NewRun = false, DateTimeOffset? StartedAt = null, DateTimeOffset? FinishedAt = null,
    bool Inferred = false);

internal sealed record StatePoint(DateTimeOffset At, string State);

internal sealed class ActivityRun
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastActive { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? End { get; set; }
    public string? Outcome { get; set; }
    public bool InferredOutcome { get; set; }
    internal DateTimeOffset MetricsAt => Outcome == "incomplete" ? LastActive : End ?? LastActive;
    public DateTimeOffset? Returning { get; set; }
    public DateTimeOffset? Docked { get; set; }
    public string? LocalName { get; set; }
    public double? DurationSeconds { get; set; }
    public double? AreaM2 { get; set; }
    public double? FilamentMm { get; set; }
    public string[] Types { get; set; } = [];
    public string[] Colors { get; set; } = [];

    public void Update(ActivitySample sample)
    {
        LocalName ??= sample.LocalName;
        DurationSeconds = sample.DurationSeconds ?? DurationSeconds;
        AreaM2 = sample.AreaM2 ?? AreaM2;
        FilamentMm = sample.FilamentMm ?? FilamentMm;
        if (sample.MaterialTypes is { Length: > 0 }) Types = sample.MaterialTypes.Take(16).ToArray();
        if (sample.MaterialColors is { Length: > 0 }) Colors = sample.MaterialColors.Take(16).ToArray();
    }

    public bool Matches(ActivitySample sample) =>
        LocalName is null || sample.LocalName is null || LocalName == sample.LocalName;
}

internal sealed class ActivityLog
{
    public List<ActivityRun> Runs { get; init; } = [];
    public StatePoint? Latest { get; set; }
    public List<StatePoint> Samples { get; init; } = [];

    // A device record can arrive after the fallback observation has closed the run.
    // Upgrade it in place, preserving the public identity across corrections.
    private bool Import(ActivitySample sample, DateTimeOffset start, DateTimeOffset end)
    {
        if (end < start || end < sample.ObservedAt.AddDays(-180) ||
            Runs.Any(r => r.StartedAt == start)) return false;
        var run = Runs.Where(r => r.StartedAt is null && r.Matches(sample) &&
            r.FirstSeen >= start && r.FirstSeen <= end)
            .MaxBy(r => r.LastActive);
        if (run is null)
        {
            run = new() { FirstSeen = sample.ObservedAt, LastActive = end };
            Runs.Add(run);
        }
        run.Update(sample);
        run.StartedAt = start;
        run.End = end;
        run.Outcome = sample.State;
        run.InferredOutcome = false;
        return true;
    }

    public bool Observe(ActivitySample s)
    {
        var at = s.ObservedAt;
        if (s.StartedAt is { } start && s.FinishedAt is { } end)
            return Import(s, start, end);

        var previous = Latest;
        if (previous?.At >= at) return false;
        var changed = previous?.State != s.State;
        Latest = new(at, s.State);
        if (changed || Samples.Count == 0 || at - Samples[^1].At >= TimeSpan.FromMinutes(15))
            Samples.Add(Latest);

        var open = Runs.SingleOrDefault(r => r.End is null);
        if (s.State is "printing" or "cleaning" or "paused")
        {
            if (open is not null && (s.NewRun || !open.Matches(s) ||
                s.DurationSeconds + 2 < open.DurationSeconds || s.AreaM2 + 0.01 < open.AreaM2))
            {
                open.End = at;
                open.Outcome = "incomplete";
                open = null;
            }
            if (open is null)
            {
                open = new() { FirstSeen = at };
                Runs.Add(open);
                changed = true;
            }
            open.LastActive = at;
            open.Update(s);
        }
        else if (s.State is "returning" or "docked")
        {
            var run = open ?? Runs.Where(r => r.End <= at && r.End >= at.AddHours(-1))
                .MaxBy(r => r.End);
            if (run is null) return changed;
            if (s.State == "returning")
            {
                if (run.Docked is null) run.Returning ??= at;
                if (open is not null)
                {
                    open.LastActive = at;
                    open.Update(s);
                }
            }
            else
            {
                if (open is not null || previous?.State is "returning" or "cleaning" or "paused") run.Docked ??= at;
                if (open is not null)
                {
                    open.End = at;
                    open.Outcome = "incomplete";
                }
            }
        }
        else if (open is not null && s.State != "unknown")
        {
            var terminal = (s.State is "completed" or "failed" or "cancelled" or "interrupted") &&
                open.Matches(s) && !(s.DurationSeconds + 2 < open.DurationSeconds) &&
                (s.Kind != "print" || s.LocalName is not null || at - open.LastActive <= TimeSpan.FromSeconds(75));
            open.End = at;
            open.Outcome = terminal ? s.State : "incomplete";
            open.InferredOutcome = s.Inferred;
            if (terminal) open.Update(s);
            changed = true;
        }
        return changed;
    }

    public void Trim(DateTimeOffset now)
    {
        Runs.RemoveAll(r => (r.End ?? r.LastActive) < now.AddDays(-180));
        if (Runs.Count > 2048)
            Runs.Remove(Runs.MinBy(r => r.End ?? DateTimeOffset.MaxValue)!);
        Samples.RemoveAll(p => p.At < now.AddDays(-32));
        if (Samples.Count > 4096) Samples.RemoveRange(0, Samples.Count - 4096);
    }
}

internal sealed class ActivityRecorder
{
    private readonly string directory;
    private readonly ILogger<ActivityRecorder> logger;
    private readonly Lock gate = new();
    private readonly Dictionary<string, ActivityLog> logs = [];
    private readonly Dictionary<string, DateTimeOffset> saved = [];
    private readonly Dictionary<string, StatePoint> recordChecks = [];

    public void RecordCheck(string kind, DateTimeOffset at, bool available)
    {
        lock (gate) recordChecks[kind] = new(at, available ? "available" : "unavailable");
    }

    public ActivityRecorder(IHostEnvironment environment, ILogger<ActivityRecorder> logger)
        : this(Path.Combine(environment.ContentRootPath, "App_Data", "operations"), logger) { }

    internal ActivityRecorder(string directory, ILogger<ActivityRecorder> logger)
    {
        this.directory = directory;
        this.logger = logger;
    }

    private string PathFor(string kind) => Path.Combine(directory, kind + "-history-v1.json");

    private ActivityLog Load(string kind)
    {
        if (logs.TryGetValue(kind, out var log)) return log;
        try
        {
            using var stream = File.OpenRead(PathFor(kind));
            if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException();
            log = JsonSerializer.Deserialize<ActivityLog>(stream) ?? throw new JsonException();
            if (log.Runs is null || log.Samples is null || log.Runs.Any(r => r is null ||
                r.Types is null || r.Colors is null) || log.Runs.Count(r => r.End is null) > 1)
                throw new InvalidDataException();
        }
        catch (FileNotFoundException) { log = new(); }
        catch (DirectoryNotFoundException) { log = new(); }
        return logs[kind] = log;
    }

    public Task RecordAsync(ActivitySample sample, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var kind = sample.Kind;
            try
            {
                var log = Load(kind);
                var changed = log.Observe(sample);
                if (!changed && sample.StartedAt.HasValue && saved.ContainsKey(kind))
                    return Task.CompletedTask;
                if (!changed && saved.TryGetValue(kind, out var last) &&
                    sample.ObservedAt - last < TimeSpan.FromMinutes(5))
                    return Task.CompletedTask;
                log.Trim(sample.ObservedAt);
                Directory.CreateDirectory(directory);
                var path = PathFor(kind);
                using (var stream = File.Create(path + ".new"))
                    JsonSerializer.Serialize(stream, log);
                File.Move(path + ".new", path, true);
                saved[kind] = sample.ObservedAt;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                saved.Remove(kind);
                logger.LogWarning("Cannot checkpoint {Kind} history ({Failure})", kind, ex.GetType().Name);
            }
        }
        return Task.CompletedTask;
    }

    internal object Read(string kind, DateTimeOffset start, DateTimeOffset end, DateTimeOffset now)
    {
        lock (gate)
        {
            try
            {
                return ActivityContext.Project(Load(kind), start, end, now, recordChecks.GetValueOrDefault(kind));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                return new { coverage = "unavailable" };
            }
        }
    }
}
