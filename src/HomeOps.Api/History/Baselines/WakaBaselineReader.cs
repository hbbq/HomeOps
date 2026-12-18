using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.History.Baselines;

internal sealed partial class WakaBaselineReader(
    IOptions<OperationsOptions> options, IHttpClientFactory clients, TimeProvider clock) : IDisposable
{
    private const int Horizon = 84;
    private const int CacheCapacity = Horizon + 2;
    private const int FetchLimit = 8;
    private const int ParallelFetches = 3;
    private const string RevisionPrefix = "waka-durations-v1";

    private readonly Dictionary<DateOnly, CacheEntry> _days = [];
    private readonly SemaphoreSlim _fill = new(1);
    private DateTimeOffset _retryAt;

    internal async Task<UsageSnapshot> LoadAsync(DateTimeOffset asOf, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = options.Value.WakaTime;
        var token = settings.OAuthAccessToken?.Trim();
        if (!settings.Enabled || token is null || !token.StartsWith("waka_tok_", StringComparison.Ordinal))
            return Unavailable("wakaNotConfigured");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 25)));
        try
        {
            await _fill.WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unavailable("wakaTimedOut");
        }

        try
        {
            var cutoff = asOf < now ? asOf : now;
            var target = DateAt(cutoff.AddTicks(-1));
            var earliest = Midnight(DateAt(cutoff).AddDays(-Horizon - 1));
            var referenceEnd = Watermark(target, cutoff, clock.GetUtcNow()) ?? cutoff;
            var dates = RequestedDates(referenceEnd, earliest);
            await Fill(dates, token, budget.Token);
            ct.ThrowIfCancellationRequested();

            var readAt = clock.GetUtcNow();
            var watermark = Watermark(target, cutoff, readAt);
            var coverage = dates.Where(date => _days.TryGetValue(date, out var entry) && entry.IsFresh(readAt))
                .ToDictionary(date => date, date => _days[date].Data!);
            foreach (var date in dates)
            {
                if (_days.TryGetValue(date, out var entry))
                    _days[date] = entry with { LastAccess = readAt };
            }
            foreach (var date in _days.OrderBy(pair => pair.Value.LastAccess)
                .Take(Math.Max(0, _days.Count - CacheCapacity)).Select(pair => pair.Key).ToArray())
            {
                _days.Remove(date);
            }

            string[] reasons = watermark is null ? ["wakaTargetUnavailable"] : [];
            if (_retryAt > readAt)
                reasons = [.. reasons, "wakaRetryDeferred"];
            if (budget.IsCancellationRequested)
                reasons = [.. reasons, "wakaTimedOut"];
            return new UsageSnapshot(earliest, watermark, Revision(coverage, watermark), reasons,
                (start, end) => Read(coverage, earliest, watermark, start, end));
        }
        finally
        {
            _fill.Release();
        }
    }

    private async Task Fill(DateOnly[] dates, string token, CancellationToken ct)
    {
        var started = clock.GetUtcNow();
        if (_retryAt > started)
            return;

        var missing = dates.Where(date => !_days.TryGetValue(date, out var entry) ||
            (!entry.IsFresh(started) && entry.RetryAt <= started)).Take(FetchLimit).ToArray();
        if (missing.Length == 0)
            return;

        using var client = clients.CreateClient("OperationsWakaTime");
        foreach (var batch in missing.Chunk(ParallelFetches))
        {
            if (ct.IsCancellationRequested || _retryAt > clock.GetUtcNow())
                break;

            var results = await Task.WhenAll(batch.Select(date => Fetch(client, date, token, ct)));
            foreach (var result in results)
            {
                if (result.Failure is { } failure && failure.StatusCode is
                    HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    if (failure.RetryAt > _retryAt)
                        _retryAt = failure.RetryAt;
                }
                _days[result.Date] = new CacheEntry(result.Data, result.RetryAt, clock.GetUtcNow());
            }
        }
    }

    private async Task<FetchResult> Fetch(HttpClient client, DateOnly date, string token, CancellationToken ct)
    {
        var uri = new Uri(FormattableString.Invariant(
            $"https://wakatime.com/api/v1/users/current/durations?date={date:yyyy-MM-dd}&timezone=Europe%2FStockholm"));
        var started = clock.GetUtcNow();
        try
        {
            using var document = await TelemetryHttp.GetAsync(client, uri, token, clock, ct);
            var data = Project(document.RootElement, date, started);
            return new(date, data, default);
        }
        catch (TelemetryRequestException failure)
        {
            return new(date, null, failure.RetryAt, failure);
        }
        catch (Exception failure) when (failure is HttpRequestException or IOException or InvalidDataException or
            JsonException or OperationCanceledException)
        {
            return new(date, null, ct.IsCancellationRequested ? default : clock.GetUtcNow().AddMinutes(1));
        }
    }

    private DateTimeOffset? Watermark(DateOnly target, DateTimeOffset cutoff, DateTimeOffset now) =>
        _days.TryGetValue(target, out var entry) && entry.IsFresh(now)
            ? Earlier(entry.Data!.Through, cutoff) : null;

    private static DateOnly[] RequestedDates(DateTimeOffset end, DateTimeOffset earliest)
    {
        var dates = new List<DateOnly>();
        var midnight = Midnight(DateAt(end));
        var lastFour = end.AddHours(-4);
        dates.AddRange(CoveredDates(lastFour, end).Reverse());
        dates.AddRange(CoveredDates(end.AddHours(-8), lastFour).Reverse());

        // Establish recent daily comparisons, then cover the weekly reference across the horizon.
        var recent = Enumerable.Range(1, 7);
        var weekly = Enumerable.Range(2, 11).Select(week => week * 7);
        var remaining = Enumerable.Range(8, Horizon - 7).Where(age => age % 7 != 0);
        foreach (var age in recent.Concat(weekly).Concat(remaining))
        {
            if (Stockholm.Match(end, age) is not { } match)
                continue;

            var historicalMidnight = Midnight(DateAt(match));
            if (historicalMidnight < match && match - historicalMidnight == end - midnight)
                dates.AddRange(CoveredDates(historicalMidnight, match));
            if (match <= lastFour)
                dates.AddRange(CoveredDates(match.AddHours(-4), match).Reverse());
            else if (match <= end.AddHours(-1))
                dates.AddRange(CoveredDates(match.AddHours(-1), match).Reverse());
        }

        return dates.Where(date => Midnight(date) >= earliest).Distinct().ToArray();
    }

    private static UsageWindow Read(Dictionary<DateOnly, DayData> coverage, DateTimeOffset earliest,
        DateTimeOffset? watermark, DateTimeOffset start, DateTimeOffset end)
    {
        if (start < earliest)
            return new(0, 0, "prehistory");
        if (watermark is null || end > watermark || start >= end)
            return new(0, 0, "wakaCoverageUnavailable");

        long ticks = 0;
        foreach (var date in CoveredDates(start, end))
        {
            var through = Earlier(end, Midnight(date.AddDays(1)));
            if (!coverage.TryGetValue(date, out var day) || day.Through < through)
                return new(0, 0, "wakaCoverageUnavailable");
            foreach (var interval in day.Intervals)
                ticks += Math.Max(0, Math.Min(interval.End, end.UtcTicks) - Math.Max(interval.Start, start.UtcTicks));
        }
        return new((long)Math.Round((decimal)ticks / TimeSpan.TicksPerMillisecond), 0);
    }

    private static IEnumerable<DateOnly> CoveredDates(DateTimeOffset start, DateTimeOffset end)
    {
        var last = DateAt(end.AddTicks(-1));
        for (var date = DateAt(start); date <= last; date = date.AddDays(1))
            yield return date;
    }

    private static DateOnly DateAt(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Stockholm.Zone).DateTime);

    private static DateTimeOffset Midnight(DateOnly date) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), Stockholm.Zone));

    private static DateTimeOffset Earlier(DateTimeOffset first, DateTimeOffset second) => first < second ? first : second;

    private static string Revision(Dictionary<DateOnly, DayData> coverage, DateTimeOffset? watermark)
    {
        if (watermark is not { } cutoff)
            return RevisionPrefix;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var input = new StringBuilder();
        foreach (var (date, day) in coverage.OrderBy(pair => pair.Key))
        {
            var through = Earlier(cutoff, day.Through).UtcTicks;
            input.Append(FormattableString.Invariant($"|{date.DayNumber}:{through}"));
            foreach (var interval in day.Intervals)
            {
                if (interval.Start >= through)
                    break;
                input.Append(FormattableString.Invariant($":{interval.Start},{Math.Min(interval.End, through)}"));
            }
            hash.AppendData(Encoding.UTF8.GetBytes(input.ToString()));
            input.Clear();
        }
        return RevisionPrefix + ":" + Convert.ToHexString(hash.GetHashAndReset());
    }

    private static UsageSnapshot Unavailable(string reason) =>
        new(null, null, RevisionPrefix, [reason], (_, _) => new UsageWindow(0, 0, reason));

    public void Dispose() => _fill.Dispose();

    private sealed record CacheEntry(DayData? Data, DateTimeOffset RetryAt, DateTimeOffset LastAccess)
    {
        internal bool IsFresh(DateTimeOffset now) => Data is { } day && day.Expires > now;
    }

    private sealed record FetchResult(DateOnly Date, DayData? Data, DateTimeOffset RetryAt,
        TelemetryRequestException? Failure = null);
}
