using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class InternetOperationsOptions : OperationsSourceOptions
{
    public int ProbeTimeoutSeconds { get; set; } = 5;
    public int UnhealthySamples { get; set; } = 3;
    public int RecoverySamples { get; set; } = 2;

    public InternetProbeOptions[] Probes { get; set; } = [];
}

internal sealed class InternetProbeOptions
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

internal sealed record InternetCheck(string Name, string State, long? ResponseTimeMs = null);
internal sealed record InternetData(string State, long? ResponseTimeMs, IReadOnlyList<InternetCheck> Checks,
    DateTimeOffset? ChangedAt, bool Checking);

internal sealed class InternetOperationsSource(
    IOptions<OperationsOptions> options, IHttpClientFactory clients, TimeProvider clock) : IOperationsSource
{
    internal const string ClientName = "OperationsInternet";
    private readonly InternetOperationsOptions _options = options.Value.Internet;
    private readonly InternetTransitions _transitions = new();
    private readonly Dictionary<Uri, DateTimeOffset> _retryAt = new();

    public string Key => "internet";
    public OperationsSourceOptions Options => _options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var probes = _options.Probes.Select(probe => (probe.Name, Uri: ParseUri(probe.Url))).ToArray();
        if (_options.IntervalSeconds < 60 || _options.ProbeTimeoutSeconds is < 1 or > 20 ||
            _options.ProbeTimeoutSeconds >= _options.TimeoutSeconds || probes.Length is < 2 or > 6 ||
            probes.Any(probe => probe.Uri is null || string.IsNullOrWhiteSpace(probe.Name) || probe.Name.Length > 32 ||
                probe.Name.Any(char.IsControl)) ||
            probes.Select(probe => probe.Uri!.IdnHost).Distinct(StringComparer.OrdinalIgnoreCase).Count() != probes.Length)
        {
            return new OperationsReading(null, null, NotConfigured: true);
        }

        using var client = clients.CreateClient(ClientName);
        var startedAt = clock.GetUtcNow();
        var results = await Task.WhenAll(probes.Select(probe =>
            ProbeAsync(probe.Name, probe.Uri!, _retryAt.GetValueOrDefault(probe.Uri!), startedAt, client, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var result in results)
        {
            if (result.RetryAt is { } retryAt)
            {
                _retryAt[result.Uri] = retryAt;
            }
        }

        var now = clock.GetUtcNow();
        var checks = results.Select(result => result.Check).ToArray();
        var successful = checks.Where(check => check.ResponseTimeMs.HasValue)
            .Select(check => check.ResponseTimeMs!.Value).Order().ToArray();
        long? median = successful.Length == 0 ? null :
            (successful[(successful.Length - 1) / 2] + successful[successful.Length / 2]) / 2;
        var transition = _transitions.Observe(Classify(checks), now, _options.UnhealthySamples, _options.RecoverySamples);
        var data = new InternetData(transition.State, median, checks, transition.ChangedAt, transition.Checking);
        return new OperationsReading(data, now, data.State,
            Events: transition.Activity is { } activity ? [activity] : null);
    }

    private async Task<ProbeResult> ProbeAsync(string name, Uri uri, DateTimeOffset retryAt, DateTimeOffset now,
        HttpClient client, CancellationToken cancellationToken)
    {
        if (retryAt > now)
        {
            return new(new(name, "deferred"), uri);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.ProbeTimeoutSeconds, 1, 20)));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd("application/dns-json");
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await client.SendAsync(request, limit.Token);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var retry = response.Headers.RetryAfter;
                var next = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(15));
                return new(new(name, "reply"), uri, next);
            }

            using var document = response.StatusCode == HttpStatusCode.OK
                ? JsonDocument.Parse(await response.Content.ReadAsStreamAsync(limit.Token)) : null;
            if (document is not null && IsSuccessfulAnswer(document.RootElement))
            {
                return new(new(name, "online", (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds)), uri);
            }

            return new(new(name, "reply"), uri);
        }
        catch (HttpRequestException exception)
        {
            var state = exception.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns",
                HttpRequestError.ConnectionError => "transport",
                _ => "indeterminate"
            };
            return new(new(name, state), uri);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(new(name, "transport"), uri);
        }
        catch (JsonException)
        {
            return new(new(name, "reply"), uri);
        }
    }

    private static bool IsSuccessfulAnswer(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object &&
        document.TryGetProperty("Status", out var status) && status.ValueKind == JsonValueKind.Number &&
        status.TryGetInt32(out var code) && code == 0 &&
        document.TryGetProperty("Answer", out var answers) && answers.ValueKind == JsonValueKind.Array &&
        answers.EnumerateArray().Any(answer => answer.ValueKind == JsonValueKind.Object &&
            answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number &&
            type.TryGetInt32(out var recordType) && recordType == 1 &&
            answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String &&
            IPAddress.TryParse(data.GetString(), out var address) && address.AddressFamily == AddressFamily.InterNetwork);

    internal static string Classify(IReadOnlyList<InternetCheck> checks)
    {
        if (checks.Count < 2)
        {
            return "unknown";
        }

        if (checks.All(check => check.State == "online"))
        {
            return "online";
        }

        if (checks.Any(check => check.State is "online" or "reply"))
        {
            return "partial";
        }

        if (checks.All(check => check.State == "dns"))
        {
            return "dnsProblem";
        }

        return checks.Count(check => check.State == "transport") >= 2 ? "outage" : "unknown";
    }

    private static Uri? ParseUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment) ? uri : null;

    private sealed record ProbeResult(InternetCheck Check, Uri Uri, DateTimeOffset? RetryAt = null);
}

internal sealed class InternetTransitions
{
    private string _state = "unknown";
    private string? _pending;
    private int _samples;
    private DateTimeOffset? _changedAt;
    private bool _outage;

    public (string State, DateTimeOffset? ChangedAt, bool Checking, OperationsEvent? Activity) Observe(
        string observation, DateTimeOffset now, int unhealthySamples, int recoverySamples)
    {
        if (observation == _state)
        {
            _pending = null;
            _samples = 0;
            return (_state, _changedAt, false, null);
        }

        _samples = _pending == observation ? _samples + 1 : 1;
        _pending = observation;
        var threshold = observation switch
        {
            "online" when _changedAt is null => 1,
            "online" => recoverySamples,
            _ => unhealthySamples
        };
        if (_samples < Math.Clamp(threshold, 1, 10))
        {
            return (_state, _changedAt, true, null);
        }

        _state = observation;
        _changedAt = now;
        _pending = null;
        _samples = 0;
        if (observation == "outage" && !_outage)
        {
            _outage = true;
            return (_state, _changedAt, false, Event("internetOutage", "warning", "Internet: flera externa kontrollpunkter svarar inte.", now));
        }

        if (observation == "online" && _outage)
        {
            _outage = false;
            return (_state, _changedAt, false, Event("internetRecovered", "info", "Internet: samtliga externa kontrollpunkter svarar igen.", now));
        }

        return (_state, _changedAt, false, null);
    }

    private static OperationsEvent Event(string type, string severity, string text, DateTimeOffset now) =>
        new($"internet:{type}:{now.UtcTicks}", "internet", null, type, null, now, severity, text, "transition");
}
