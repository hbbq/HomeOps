using System.Text.Json.Serialization;

namespace HomeOps.Api.Displays.Physical;

internal sealed record RenderHeartbeat(
    string DocumentId, int Sequence, int ViewportWidth, int ViewportHeight,
    int DocumentHeight, int Panels, int FailedWidgets, string? LaunchId = null, RenderFrameMetrics? Fit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ContextualPanels = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeveloperTopbarRender? DeveloperTopbar = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ScopedQuotaPanels = null)
{
    internal bool IsValid(int expectedPanels, bool allowExtraPanel = false, bool allowScopedQuotaPanel = false) =>
        IsId(DocumentId) && (LaunchId is null || IsId(LaunchId)) &&
        Sequence > 0 && ViewportWidth is > 0 and <= 8192 && ViewportHeight is > 0 and <= 8192 &&
        DocumentHeight is > 0 and <= 32_768 &&
        (ContextualPanels is null || allowExtraPanel && ContextualPanels == 1) &&
        (ScopedQuotaPanels is null || allowScopedQuotaPanel && ScopedQuotaPanels == 1) &&
        Panels == expectedPanels + (ContextualPanels ?? 0) + (ScopedQuotaPanels ?? 0) &&
        FailedWidgets >= 0 && FailedWidgets <= Panels &&
        (Fit is null || Fit.IsValid()) && (DeveloperTopbar is null || DeveloperTopbar.IsValid());

    internal static bool IsId(string? value) =>
        value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal sealed record DeveloperTopbarRender(int Height, int? ChromiumMajor, int? WeatherCode, bool WeatherDrawable)
{
    internal bool IsValid() => Height is >= 0 and <= 1080 && ChromiumMajor is null or (>= 1 and <= 999) &&
        WeatherCode is null or (>= 1 and <= 27);
}

internal sealed record RenderFrameMetrics(int Width, int Height, double PixelRatio, double Scale)
{
    internal bool IsValid() => Width is > 0 and <= 8192 && Height is > 0 and <= 8192 &&
        PixelRatio is > 0 and <= 8 && Scale is > 0 and <= 8;
}

internal enum DisplayFeedKind { Overview, Claude }

internal sealed class DisplayDeliveryHealth(TimeProvider clock)
{
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(35);
    private readonly object _gate = new();
    private readonly Queue<string> _retiredDocuments = new();
    private RenderHeartbeat? _render;
    private DateTimeOffset? _lastRenderAt;
    private string _listenerState = "starting";
    private string? _profile;
    private FeedObservation _overview = new();
    private FeedObservation _claude = new();

    internal void SetListener(string state, string? profile = null)
    {
        lock (_gate)
        {
            _listenerState = state;
            _profile = profile;
        }
    }

    internal bool ObserveRender(RenderHeartbeat report)
    {
        lock (_gate)
        {
            if (_retiredDocuments.Contains(report.DocumentId) ||
                _render?.DocumentId == report.DocumentId && report.Sequence <= _render.Sequence)
            {
                return false;
            }

            if (_render is not null && _render.DocumentId != report.DocumentId)
            {
                _retiredDocuments.Enqueue(_render.DocumentId);
                if (_retiredDocuments.Count > 16)
                    _retiredDocuments.Dequeue();
            }

            _render = report;
            _lastRenderAt = clock.GetUtcNow();
            return true;
        }
    }

    internal void ObserveFeed(DisplayFeedKind kind, DisplayFeed? feed)
    {
        lock (_gate)
        {
            ref var observation = ref (kind == DisplayFeedKind.Overview ? ref _overview : ref _claude);
            var now = clock.GetUtcNow();
            observation = feed is null
                ? observation with { LastAttemptAt = now, Failed = true }
                : new(now, now, feed.DataAt, feed.SourceStatus);
        }
    }

    internal DisplayDeliveryStatus Snapshot()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var renderState = _lastRenderAt is null ? "waiting" : now - _lastRenderAt > RenderTimeout ? "stale" :
                _render!.FailedWidgets > 0 || _render.DocumentHeight > _render.ViewportHeight ? "degraded" : "fresh";
            return new(_listenerState, _profile, new(renderState, _lastRenderAt, _render),
                _overview.Status(now), _claude.Status(now));
        }
    }

    private sealed record FeedObservation(DateTimeOffset? LastAttemptAt = null, DateTimeOffset? LastSuccessAt = null,
        DateTimeOffset? DataAt = null, string? SourceStatus = null, bool Failed = false)
    {
        internal DisplayFeedStatus Status(DateTimeOffset now)
        {
            var state = Failed ? "unavailable" : LastSuccessAt is null ? "waiting" :
                now - LastSuccessAt > FeedTimeout ? "stale" : "fresh";
            return new(state, LastAttemptAt, LastSuccessAt, DataAt, SourceStatus);
        }
    }
}

internal sealed record DisplayDeliveryStatus(string Listener, string? Profile,
    DisplayRenderStatus Render, DisplayFeedStatus OverviewFeed, DisplayFeedStatus ClaudeFeed);

internal sealed record DisplayRenderStatus(string State, DateTimeOffset? LastRenderAt, RenderHeartbeat? Report);

internal sealed record DisplayFeedStatus(string State, DateTimeOffset? LastAttemptAt, DateTimeOffset? LastSuccessAt,
    DateTimeOffset? DataAt, string? SourceStatus);
