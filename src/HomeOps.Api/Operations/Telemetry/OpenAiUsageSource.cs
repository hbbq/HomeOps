using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class OpenAiUsageOptions : OperationsSourceOptions
{
    public string? AdminApiKey { get; set; }
    public decimal? MonthToDateAlertAmount { get; set; }
    public string AlertCurrency { get; set; } = "USD";
}

internal sealed class OpenAiUsageSource(IOptions<OperationsOptions> options, IHttpClientFactory clients, TimeProvider clock)
    : IOperationsSource
{
    private static readonly string[] UsageKinds =
        ["completions", "images", "audio_speeches", "audio_transcriptions", "embeddings"];

    private readonly OpenAiUsageOptions _options = options.Value.OpenAiUsage;
    private readonly Dictionary<string, DateTimeOffset> _optionalRetry = new(StringComparer.Ordinal);
    private readonly OpenAiProjectCatalog _catalog = new(clock);
    private DateTimeOffset? _costRetry;
    private (DateOnly Month, decimal? Amount)? _previousMonth;

    public string Key => "openAiUsage";
    public OperationsSourceOptions Options => _options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        var secret = _options.AdminApiKey?.Trim();
        if (string.IsNullOrEmpty(secret))
        {
            return new(null, null, NotConfigured: true);
        }

        var now = clock.GetUtcNow();
        if (_costRetry is { } retryAt && retryAt > now)
        {
            throw new OperationsDeferredException();
        }

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var month = today.AddDays(1 - today.Day);
        var lastSeven = today.AddDays(-6);
        var lastThirty = today.AddDays(-29);
        using var client = clients.CreateClient("OperationsOpenAi");
        var costStart = month < lastThirty ? month : lastThirty;
        var costs = await ReadCostAsync(client, secret, costStart, now, cancellationToken);
        _costRetry = null;

        // These sections have their own retry deadlines. A failed usage endpoint does not erase costs.
        // The optional requests are parallel, while this source still permits only one poll at a time.
        var catalogTask = _catalog.RefreshAsync(client, secret, cancellationToken);
        var usageResults = await Task.WhenAll(UsageKinds.Select(kind =>
            ReadUsageAsync(client, kind, secret, lastSeven, now, cancellationToken)));
        await catalogTask;
        foreach (var result in usageResults)
        {
            if (result.Next is { } deadline)
            {
                _optionalRetry[result.Kind] = deadline;
            }
            else
            {
                _optionalRetry.Remove(result.Kind);
            }
        }

        var currentMonth = Amounts(costs.Values.Where(day => day.Date >= month).SelectMany(day => day.Lines));
        var todayAmounts = Amounts(costs.Values.Where(day => day.Date == today).SelectMany(day => day.Lines));
        var sevenAmounts = Amounts(costs.Values.Where(day => day.Date >= lastSeven).SelectMany(day => day.Lines));
        var thirtyAmounts = Amounts(costs.Values.Where(day => day.Date >= lastThirty).SelectMany(day => day.Lines));
        var days = Enumerable.Range(0, 30).Select(index =>
        {
            var date = lastThirty.AddDays(index);
            return costs.TryGetValue(date, out var day)
                ? new OpenAiCostDay(date, Amounts(day.Lines), true) { Complete = BucketComplete(date, day.Through, now) }
                : new OpenAiCostDay(date, [], false);
        }).ToArray();

        var projects = Projects(costs.Values.Where(day => day.Date >= lastThirty));
        var monthProjects = Projects(costs.Values.Where(day => day.Date >= month));

        var available = usageResults.Where(result => result.Rows is not null).ToArray();
        var categories = available.Select(result => AggregateUsage(result.Kind, result.Rows!)).ToArray();
        var models = available.SelectMany(result => result.Rows!
                .GroupBy(row => row.Model, StringComparer.Ordinal)
                .Select(group => (Name: group.Key, Metric: AggregateUsage(result.Kind, group.ToArray()))))
            .OrderByDescending(item => item.Metric.Requests)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .Take(40)
            .Select(item => new OpenAiModelUsage(item.Name, item.Metric.Kind, item.Metric.Requests,
                item.Metric.InputTokens, item.Metric.OutputTokens, item.Metric.CachedInputTokens,
                item.Metric.Images, item.Metric.Characters, item.Metric.Seconds))
            .ToArray();

        var reportedThrough = costs.Count == 0 ? (DateTimeOffset?)null : costs.Values.Max(day => day.Through);
        var coverage = new OpenAiCostCoverage(Covers(today), Covers(lastSeven), Covers(lastThirty), Covers(month));
        var (todayTokens, todayTokensComplete) = TodayTokenTotal(usageResults, today);
        var payload = new OpenAiUsageData(todayAmounts, sevenAmounts, thirtyAmounts, currentMonth, days, projects, models,
            categories, false, "UTC", reportedThrough, coverage,
            usageResults.Where(result => result.Rows is null).Select(result => result.Kind).ToArray())
        {
            MonthProjects = monthProjects,
            ProjectCatalog = _catalog.Status,
            IncompleteUsageSections = available.Where(result => !result.Complete).Select(result => result.Kind).ToArray(),
            ProjectReports = ProjectReports(costs.Values, available, _catalog.Entries, today, month, currentMonth, coverage.MonthToDate),
            TodayTokens = todayTokens,
            TodayTokensComplete = todayTokensComplete,
            MonthCostAlertActive = coverage.MonthToDate && _options.MonthToDateAlertAmount is > 0 &&
                Currency(_options.AlertCurrency) is { } currency &&
                currentMonth.FirstOrDefault(cost => cost.Currency == currency) is { } reported
                    ? reported.Amount >= _options.MonthToDateAlertAmount : null
        };
        var observed = clock.GetUtcNow();
        return new(payload, reportedThrough ?? observed, SucceededAt: observed,
            Events: CostAlert(currentMonth, month, coverage.MonthToDate, observed));

        bool Covers(DateOnly start) => Enumerable.Range(0, today.DayNumber - start.DayNumber + 1)
            .Select(index => start.AddDays(index))
            .All(date => costs.TryGetValue(date, out var day) && BucketComplete(date, day.Through, now));
    }

    private static bool BucketComplete(DateOnly date, DateTimeOffset through, DateTimeOffset now)
    {
        var midnight = new DateTimeOffset(date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return through.ToUnixTimeSeconds() >= Math.Min(midnight.ToUnixTimeSeconds(), now.ToUnixTimeSeconds());
    }

    private IReadOnlyList<OperationsEvent> CostAlert(OpenAiMoney[] monthly, DateOnly month, bool complete, DateTimeOffset now)
    {
        if (_options.MonthToDateAlertAmount is not { } threshold || threshold <= 0 ||
            Currency(_options.AlertCurrency) is not { } currency || !complete)
        {
            return [];
        }

        var amount = monthly.FirstOrDefault(cost => cost.Currency == currency)?.Amount;
        var previous = _previousMonth;
        _previousMonth = (month, amount);
        if (previous is { } baseline && baseline.Month == month && baseline.Amount < threshold && amount >= threshold)
        {
            var period = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            return [new OperationsEvent($"openai:month-cost:{period}:{currency}",
                Key, null, "apiCostThreshold", null, now, "info",
                $"OpenAI API passerade den valda månadsgränsen ({currency}).", "transition")];
        }
        return [];
    }

    private async Task<Dictionary<DateOnly, CostBucket>> ReadCostAsync(HttpClient client, string secret,
        DateOnly since, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var buckets = new Dictionary<DateOnly, CostBucket>();
        try
        {
            await ReadPagesAsync(client, "costs", ["project_id"], 31, secret, since, now, ReadBucket, cancellationToken);
        }
        catch (TelemetryRequestException error)
        {
            _costRetry = error.RetryAt;
            throw;
        }
        return buckets;

        void ReadBucket(JsonElement bucket, DateOnly date, DateTimeOffset through)
        {
            var lines = TelemetryHttp.Array(bucket, "results").EnumerateArray().Select(entry =>
            {
                if (!entry.TryGetProperty("amount", out var amount) ||
                    !amount.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Number ||
                    !value.TryGetDecimal(out var cost) ||
                    Currency(TelemetryHttp.String(amount, "currency")) is not { } currency)
                {
                    throw new InvalidDataException("Incomplete OpenAI cost data.");
                }

                return new CostLine(ProjectId(entry, secret), currency, cost);
            }).ToArray();
            buckets.Add(date, new(date, through, lines));
        }
    }

    private async Task<UsageResult> ReadUsageAsync(
        HttpClient client, string kind, string secret, DateOnly since, DateTimeOffset now, CancellationToken token)
    {
        if (_optionalRetry.TryGetValue(kind, out var imminent) && imminent > now)
        {
            return new(kind, null, false, false, imminent);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromSeconds(12));
        var rows = new List<UsageRow>();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var todayComplete = false;
        var completeDays = 0;
        try
        {
            await ReadPagesAsync(client, $"usage/{kind}", ["project_id", "model"], 7, secret, since, now, ReadBucket, bounded.Token);
            return new(kind, rows.ToArray(), todayComplete, completeDays == today.DayNumber - since.DayNumber + 1, null);
        }
        catch (TelemetryRequestException error)
        {
            return new(kind, null, false, false, error.RetryAt);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException or
            InvalidOperationException || error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return new(kind, null, false, false, now.AddMinutes(5));
        }

        void ReadBucket(JsonElement bucket, DateOnly date, DateTimeOffset through)
        {
            if (BucketComplete(date, through, now))
            {
                completeDays++;
                todayComplete |= date == today;
            }
            foreach (var row in TelemetryHttp.Array(bucket, "results").EnumerateArray())
            {
                rows.Add(new(date, ProjectId(row, secret), TelemetryHttp.DisplayName(TelemetryHttp.String(row, "model"), secret) ?? "Okänd modell",
                    TelemetryHttp.NonNegativeInteger(row, "num_model_requests"),
                    TelemetryHttp.NonNegativeInteger(row, "input_tokens"),
                    TelemetryHttp.NonNegativeInteger(row, "output_tokens"),
                    TelemetryHttp.NonNegativeInteger(row, "input_cached_tokens"),
                    TelemetryHttp.NonNegativeInteger(row, "images"),
                    TelemetryHttp.NonNegativeInteger(row, "characters"),
                    TelemetryHttp.NonNegativeInteger(row, "seconds")));
            }
        }
    }

    private async Task ReadPagesAsync(HttpClient client, string path, string[] dimensions, int limit, string secret,
        DateOnly since, DateTimeOffset now, Action<JsonElement, DateOnly, DateTimeOffset> readBucket, CancellationToken token)
    {
        var start = new DateTimeOffset(since.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var end = Math.Max(start + 1, now.ToUnixTimeSeconds());
        var uri = FormattableString.Invariant(
            $"https://api.openai.com/v1/organization/{path}?start_time={start}&end_time={end}&bucket_width=1d&limit={limit}") +
            string.Concat(dimensions.Select(dimension => "&group_by=" + dimension));
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var dates = new HashSet<DateOnly>();
        var cursor = "";
        for (var page = 0; page < 12; page++)
        {
            var request = new Uri(uri + cursor);
            using var content = await TelemetryHttp.GetAsync(client, request, secret, clock, token);
            var root = content.RootElement;
            foreach (var bucket in TelemetryHttp.Array(root, "data").EnumerateArray())
            {
                if (TelemetryHttp.NonNegativeInteger(bucket, "start_time") is not { } startTime ||
                    TelemetryHttp.NonNegativeInteger(bucket, "end_time") is not { } endTime ||
                    startTime < start || startTime >= end || endTime <= startTime ||
                    startTime % 86400 != 0 || endTime - startTime > 86400)
                {
                    throw new InvalidDataException("Invalid OpenAI usage bucket boundaries.");
                }
                var date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds(startTime).UtcDateTime);
                if (!dates.Add(date))
                {
                    throw new InvalidDataException("Repeated OpenAI usage bucket.");
                }
                var through = DateTimeOffset.FromUnixTimeSeconds(Math.Min(endTime, end));
                readBucket(bucket, date, through);
            }

            if (!root.TryGetProperty("has_more", out var hasMore) ||
                hasMore.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidDataException("Invalid OpenAI usage pagination.");
            }
            if (!hasMore.GetBoolean())
            {
                return;
            }

            var next = TelemetryHttp.String(root, "next_page");
            if (string.IsNullOrWhiteSpace(next) || next.Length > 1024 ||
                next.Contains(secret, StringComparison.Ordinal) || !cursors.Add(next))
            {
                throw new InvalidDataException("Invalid OpenAI usage pagination.");
            }
            cursor = "&page=" + Uri.EscapeDataString(next);
        }
        throw new InvalidDataException("OpenAI usage exceeded the page limit.");
    }

    private static string? Currency(string? value) =>
        value is { Length: 3 } && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : null;

    private static OpenAiMoney[] Amounts(IEnumerable<CostLine> lines) =>
        lines.GroupBy(line => line.Currency, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new OpenAiMoney(group.Key, group.Sum(line => line.Cost)))
            .ToArray();

    private static OpenAiCostProject[] Projects(IEnumerable<CostBucket> days) =>
        days.SelectMany(day => day.Lines)
            .GroupBy(line => line.Project, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new OpenAiCostProject(group.Key ?? "Utan projekt", Amounts(group)))
            .ToArray();

    private static string? ProjectId(JsonElement row, string secret) =>
        TelemetryHttp.String(row, "project_id") is { } id
            ? TelemetryHttp.DisplayName(id, secret) ?? "[redacted]"
            : null;

    private static OpenAiProjectReport[] ProjectReports(IEnumerable<CostBucket> days,
        UsageResult[] usage,
        IReadOnlyDictionary<string, OpenAiCatalogEntry> catalog, DateOnly today, DateOnly month,
        OpenAiMoney[] organizationMonth, bool completeMonth)
    {
        var charges = days.SelectMany(day => day.Lines.Select(line => (day.Date, Line: line)))
            .ToLookup(item => item.Line.Project, StringComparer.Ordinal);
        var measurements = usage.SelectMany(section => section.Rows!.Select(row => (section.Kind, Row: row)))
            .ToLookup(item => item.Row.Project, StringComparer.Ordinal);
        var ids = catalog.Keys.Cast<string?>().Concat(charges.Select(group => group.Key))
            .Concat(measurements.Select(group => group.Key)).Distinct(StringComparer.Ordinal);
        var reports = new List<OpenAiProjectReport>();
        foreach (var id in ids)
        {
            var project = id is null ? null : catalog.GetValueOrDefault(id);
            var lines = charges[id];
            var rows = measurements[id];
            if (project?.Kind != "active" && !lines.Any(item => item.Line.Cost != 0) && !rows.Any(item => item.Row.HasActivity))
                continue;

            OpenAiMoney[] Since(DateOnly start) => Amounts(lines.Where(item => item.Date >= start).Select(item => item.Line));
            var monthly = Since(month);
            var shares = organizationMonth.Select(total =>
            {
                var amount = monthly.FirstOrDefault(item => item.Currency == total.Currency)?.Amount;
                if (amount is null && completeMonth) amount = 0;
                return new OpenAiCostShare(total.Currency, total.Amount == 0 ? null : amount / total.Amount);
            }).ToArray();
            var metrics = rows.GroupBy(item => item.Kind)
                .Select(group => AggregateUsage(group.Key, group.Select(item => item.Row).ToArray())).ToArray();
            reports.Add(new(id, project?.Name ?? id ?? "Utan projekt", project?.Kind ?? (id is null ? "unattributed" : "unknown"),
                Since(today), Since(today.AddDays(-6)), monthly, Since(today.AddDays(-29)), shares, metrics));
        }
        return reports.OrderBy(report => report.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(report => report.Id, StringComparer.Ordinal).ToArray();
    }

    // Completions and embeddings are the token-reporting endpoints collected by this source.
    // Distinguish an explicitly empty current bucket from one the provider has yet to report.
    private static (long? Tokens, bool Complete) TodayTokenTotal(
        UsageResult[] results, DateOnly today)
    {
        decimal subtotal = 0;
        var completedEndpoints = 0;
        foreach (var result in results.Where(result => result.Kind is "completions" or "embeddings"))
        {
            if (result.Rows is null)
                continue;

            var rows = result.Rows.Where(row => row.Date == today).ToArray();
            var includeOutput = result.Kind == "completions";
            if (rows.Any(row => row.InputTokens is null || includeOutput && row.OutputTokens is null))
                continue;

            subtotal += rows.Sum(row => (decimal)row.InputTokens!.Value + (includeOutput ? row.OutputTokens!.Value : 0));
            if (result.TodayComplete) completedEndpoints++;
        }

        if (subtotal > long.MaxValue || completedEndpoints < 2 && subtotal == 0)
            return (null, false);

        return ((long)subtotal, completedEndpoints == 2);
    }

    private static OpenAiUsageMetric AggregateUsage(string kind, UsageRow[] rows) => new(kind,
        Sum(rows, row => row.Requests), Sum(rows, row => row.InputTokens), Sum(rows, row => row.OutputTokens),
        Sum(rows, row => row.CachedInputTokens), Sum(rows, row => row.Images), Sum(rows, row => row.Characters),
        Sum(rows, row => row.Seconds));

    private static long? Sum(UsageRow[] rows, Func<UsageRow, long?> value)
    {
        if (rows.Length == 0)
        {
            return null;
        }
        long total = 0;
        foreach (var row in rows)
        {
            if (value(row) is not { } count || count > long.MaxValue - total)
            {
                return null;
            }
            total += count;
        }
        return total;
    }

    private sealed record UsageResult(string Kind, UsageRow[]? Rows, bool TodayComplete, bool Complete, DateTimeOffset? Next);
    private sealed record CostLine(string? Project, string Currency, decimal Cost);
    private sealed record CostBucket(DateOnly Date, DateTimeOffset Through, CostLine[] Lines);
    private sealed record UsageRow(DateOnly Date, string? Project, string Model, long? Requests, long? InputTokens, long? OutputTokens,
        long? CachedInputTokens, long? Images, long? Characters, long? Seconds)
    {
        public bool HasActivity => Requests > 0 || InputTokens > 0 || OutputTokens > 0 || CachedInputTokens > 0 ||
            Images > 0 || Characters > 0 || Seconds > 0;
    }
}

internal sealed record OpenAiCostShare(string Currency, decimal? Fraction);
internal sealed record OpenAiProjectReport(string? Id, string Name, string Kind, OpenAiMoney[] Today,
    OpenAiMoney[] LastSevenDays, OpenAiMoney[] MonthToDate, OpenAiMoney[] LastThirtyDays, OpenAiCostShare[] MonthShare,
    OpenAiUsageMetric[] Usage);
internal sealed record OpenAiMoney(string Currency, decimal Amount)
{
    public string AmountExact => Amount.ToString(CultureInfo.InvariantCulture);
}
internal sealed record OpenAiCostDay(DateOnly Date, OpenAiMoney[] Amounts, bool Reported)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool Complete { get; init; }
}
internal sealed record OpenAiCostProject(string Name, OpenAiMoney[] Amounts);
internal sealed record OpenAiCostCoverage(bool Today, bool LastSevenDays, bool LastThirtyDays, bool MonthToDate);
internal sealed record OpenAiModelUsage(string Name, string Kind, long? Requests, long? InputTokens, long? OutputTokens,
    long? CachedInputTokens, long? Images, long? Characters, long? Seconds);
internal sealed record OpenAiUsageMetric(string Kind, long? Requests, long? InputTokens, long? OutputTokens,
    long? CachedInputTokens, long? Images, long? Characters, long? Seconds);
internal sealed record OpenAiUsageData(OpenAiMoney[] Today, OpenAiMoney[] LastSevenDays, OpenAiMoney[] LastThirtyDays,
    OpenAiMoney[] MonthToDate, OpenAiCostDay[] Days, OpenAiCostProject[] Projects, OpenAiModelUsage[] Models,
    OpenAiUsageMetric[] Usage, bool CreditsAvailable, string Timezone, DateTimeOffset? CostReportedThrough,
    OpenAiCostCoverage Coverage, string[] MissingSections)
{
    public string[] IncompleteUsageSections { get; init; } = [];
    public OpenAiProjectReport[] ProjectReports { get; init; } = [];
    public OpenAiCatalogStatus ProjectCatalog { get; init; } = new("unavailable", null);
    public OpenAiCostProject[] MonthProjects { get; init; } = [];
    public long? TodayTokens { get; init; }
    public bool TodayTokensComplete { get; init; }
    public bool? MonthCostAlertActive { get; init; }
}
