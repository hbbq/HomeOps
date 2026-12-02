using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal sealed record DisplayOperationalEvent(DateTimeOffset At, string Category, string Action, string Outcome, string? Reason);

internal sealed class DisplayOperationalHistory(TimeProvider clock, ILogger<DisplayOperationalHistory> logger, string? stateRoot = null)
{
    internal const int Capacity = 40;
    private const int Version = 1;
    private const int MaxBytes = 16_384;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    private readonly object _gate = new();
    private readonly List<DisplayOperationalEvent> _events = [];
    private Guid? _receiver;
    private string? _directory;
    private DisplayCastCommandStatus? _castCommand;
    private (string State, string? Reason)? _cast;
    private int _helperGeneration;
    private (string State, DateTimeOffset At)? _authentication;
    private (string Mode, bool Held, string Intent)? _presence;
    private string? _sensor;

    internal void Initialize(string receiverId)
    {
        if (!Guid.TryParse(receiverId, out var receiver) || receiver == Guid.Empty)
            return;

        lock (_gate)
        {
            if (_receiver == receiver)
                return;

            var root = stateRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _receiver = receiver;
            _directory = string.IsNullOrEmpty(root) ? null : Path.Combine(root, "BQ", "HomeOps", "PhysicalDisplay",
                receiver.ToString("N"));
            _events.Clear();
            _castCommand = null;
            _cast = null;
            _helperGeneration = 0;
            _authentication = null;
            _presence = null;
            _sensor = null;
            Load();
        }
    }

    internal IReadOnlyList<DisplayOperationalEvent> Snapshot()
    {
        lock (_gate)
            return _events.OrderByDescending(item => item.At).ToArray();
    }

    internal void ObserveCast(DisplayControllerStatus? cast)
    {
        if (cast is null)
            return;

        lock (_gate)
        {
            var changed = false;
            if (cast.State is "healthy" or "busy" or "ambiguous" or "receiver-unavailable" or "receiver-grace" or
                "recovering" or "retry-exhausted" or "data-unavailable" or "render-degraded" or "delivery-unavailable")
            {
                var state = (cast.State, SafeReason(cast.Reason));
                if (state != _cast)
                {
                    _cast = state;
                    changed = Add(clock.GetUtcNow(), "cast", "state", state.State, state.Item2);
                }
            }

            if (cast.LastCommand is { Operation: "launch" or "stop" } command && command != _castCommand)
            {
                _castCommand = command;
                changed |= Add(command.At, "cast", command.Operation, command.Outcome, cast.Reason);
            }

            if (cast.HelperGeneration > _helperGeneration)
            {
                if (_helperGeneration > 0)
                    changed |= Add(clock.GetUtcNow(), "cast", "helper", "restarted");
                _helperGeneration = cast.HelperGeneration;
            }

            if (changed)
                Save();
        }
    }

    internal void ObservePower(DisplayPowerStatus? power)
    {
        if (power?.LastAuthenticationAt is not { } at ||
            power.Authentication is not ("ready" or "missing" or "unreadable" or "unavailable" or "reauthorization-required" or "unknown"))
        {
            return;
        }

        lock (_gate)
        {
            var previous = _authentication;
            if (previous is { At: var last } && at <= last)
                return;

            _authentication = (power.Authentication, at);
            if (previous?.State == power.Authentication && power.LastAuthenticationOutcome != "authenticated")
                return;

            if (Add(at, "assistant", "authentication", power.Authentication, power.LastAuthenticationOutcome))
                Save();
        }
    }

    internal void ObservePresence(DisplayPresenceStatus? presence)
    {
        if (presence is null)
            return;

        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var changed = false;
            var previous = _presence;
            _presence = (presence.Mode, presence.Held, presence.Desired);
            if (previous?.Mode != presence.Mode)
                changed |= Add(now, "presence", "mode", presence.Mode);
            if (previous is null ? presence.Held : previous.Value.Held != presence.Held)
                changed |= Add(now, "presence", "hold", presence.Held ? "held" : "resumed");
            if (previous?.Intent != presence.Desired && presence.Desired is "on" or "off")
                changed |= Add(now, "presence", "intent", presence.Desired, presence.Reason);

            // Checking history is a routine stage. Report changes that affect whether Auto can act.
            if (presence.SensorStatus is "fresh" or "stale" or "missing" or "unavailable" or "history-unavailable" &&
                presence.SensorStatus != _sensor)
            {
                _sensor = presence.SensorStatus;
                if (_sensor != "fresh" || previous is not null)
                    changed |= Add(now, "presence", "sensor", _sensor, presence.Reason);
            }

            if (changed)
                Save();
        }
    }

    internal void RecordAction(string category, string action, string outcome, string? reason = null)
    {
        lock (_gate)
        {
            if (Add(clock.GetUtcNow(), category, action, outcome, reason))
                Save();
        }
    }

    private bool Add(DateTimeOffset at, string category, string action, string outcome, string? reason = null)
    {
        if (!AllowedAction(category, action))
            return false;

        _events.Add(new(at, category, action, SafeOutcome(outcome), SafeReason(reason)));
        if (_events.Count > Capacity)
            _events.RemoveAt(0);
        return true;
    }

    private void Load()
    {
        if (_directory is null)
            return;

        try
        {
            using var stream = File.OpenRead(Path.Combine(_directory, "operational-history.v1.json"));
            var buffer = new byte[MaxBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var history = length <= MaxBytes ? JsonSerializer.Deserialize<StoredHistory>(buffer.AsSpan(0, length), Json) : null;
            if (history is not { Version: Version, Events.Length: <= Capacity } || history.ReceiverId != _receiver)
            {
                logger.LogWarning("Physical display operational history did not match the configured display or supported schema");
                return;
            }

            foreach (var item in history.Events)
                if (item is not null && item.At >= DateTimeOffset.UnixEpoch)
                    Add(item.At, item.Category, item.Action, item.Outcome, item.Reason);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Physical display operational history could not be read ({FailureType})", error.GetType().Name);
        }
    }

    private void Save()
    {
        if (_directory is null || _receiver is not { } receiver)
            return;

        var path = Path.Combine(_directory, "operational-history.v1.json");
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new StoredHistory(Version, receiver, _events.ToArray()), Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Physical display operational history could not be saved ({FailureType})", error.GetType().Name);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool AllowedAction(string category, string action) => (category, action) switch
    {
        ("cast", "state" or "launch" or "stop" or "helper" or "restart") => true,
        ("power", "on" or "off" or "check-auth") => true,
        ("assistant", "authentication" or "check-auth") => true,
        ("presence", "mode" or "hold" or "intent" or "sensor" or "on" or "off" or "resume" or
            "auto" or "always-on" or "always-off") => true,
        ("controller", "pause" or "resume" or "restart") => true,
        ("dashboard", "restart") => true,
        ("configuration", "save") => true,
        _ => false
    };

    private static string SafeOutcome(string? outcome) => outcome is "healthy" or "busy" or "ambiguous" or
        "receiver-unavailable" or "receiver-grace" or "recovering" or "retry-exhausted" or "data-unavailable" or
        "render-degraded" or "delivery-unavailable" or "restarted" or "ready" or "missing" or "unreadable" or
        "unavailable" or "reauthorization-required" or "auto" or "always-on" or "always-off" or "held" or "resumed" or
        "on" or "off" or "fresh" or "stale" or "history-unavailable" or "ok" or "paused" or "blocked" or "completed" or
        "cancelled" or "failed" or "saved" or "unchanged" or "restart-required" or "invalid" or "invalid-request" or
        "invalid-command" or "invalid-configuration" or "configuration-invalid" or "not-found" or "persist-failed" or
        "storage-unavailable" or "store-unavailable" or "conflict" or "disabled" or "timeout" or "off-cooldown" or
        "power-command-in-progress" or "controller-unavailable" or "presence-changed" or "presence-hold-unavailable" or
        "intent-store-failed" or "transition-failed" or "transport-error" or "transport-unknown" or "dependency-error" or
        "not-discovered" or "identity-mismatch" or "peer-mismatch" or "guard-rejected" or "ownership-changed" or
        "owned-session-required" or "render-proof-stale" or "unrelated-cast-session" or "dashcast-session-unowned" or
        "restart-proof-pending" or "restart-proof-expired" or "restart-proof-mismatch" or "launch-proof-pending" or
        "launch-proof-expired" or "render-ownership-changed" or "recovery-held" or "restart-blocked" or
        "cast-stop-unconfirmed" or "cast-launch-unconfirmed" or "cast-launch-requested" or "request-completed" or
        "authenticated" or "credential-missing" or "credential-unreadable" or "credential-write-failed" or
        "refresh-failed" or "service-rejected" or "helper-busy" or "helper-cleanup-failed" or "helper-exited" or
        "helper-protocol-error" or "helper-timeout" or "helper-unavailable"
        ? outcome : "unknown";

    private static string? SafeReason(string? reason) => reason is "motion-window-active" or "inactivity-deadline-reached" or
        "mode-always-on" or "mode-always-off" or "operator-hold" or "presence-store-unavailable" or "waiting-for-motion" or
        "waiting-for-inactive" or "waiting-for-cast-ownership" or "power-command-deferred" or "automatic-attempt-settled" or
        "power-controller-unavailable" or "sensor-stale" or "sensor-missing" or "sensor-unavailable" or
        "sensor-history-unavailable" or "sensor-state-unknown" or "listener-not-ready" or "render-current-feeds-not-fresh" or
        "render-current-with-widget-or-layout-issues" or "render-stale" or "render-resumed" or "delivery-projection-unavailable" or
        "stale-render-stop-requested" or "waiting-after-session-exit" or "launch-unconfirmed" or "automatic-retry-limit" or
        "automatic-retry-delay" ? reason : SafeOutcome(reason) is { } known && known != "unknown" ? known : null;

    private sealed record StoredHistory(int Version, Guid ReceiverId, DisplayOperationalEvent[] Events);
}
