using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class GitHubRestClient(TimeProvider clock)
{
    private const string Host = "https://api.github.com";
    private const int MaxCachedPages = 384;
    private const int MaximumBodyBytes = 8 * 1024 * 1024;
    private readonly Dictionary<string, Page> _pages = new(StringComparer.Ordinal);
    private int _rateLimitFailures;
    private DateTimeOffset _retryAt;
    private int _remainingRequests;
    private long _started;

    public int Requests { get; private set; }
    public int Revalidated { get; private set; }
    public DateTimeOffset? RetryAt => _retryAt > clock.GetUtcNow() ? _retryAt : null;
    public string? BackoffStatus { get; private set; }

    public void BeginCycle(int requestLimit)
    {
        Requests = 0;
        Revalidated = 0;
        _remainingRequests = requestLimit;
        _started = clock.GetTimestamp();
    }

    public async Task<GitHubPart<T>> GetAsync<T>(HttpClient client, string token, string path,
        Func<JsonElement, T> parse, CancellationToken cancellationToken) where T : class
    {
        var reply = await ReadPageAsync(client, token, new Uri(Host + path), parse, cancellationToken);
        return new(reply.Data, reply.Status);
    }

    public async Task<GitHubCollection<T>> ReadPagesAsync<T>(HttpClient client, string token, string path,
        long repositoryId, int pageLimit, Func<JsonElement, T[]> parse, CancellationToken cancellationToken,
        Func<T[], bool>? pastWindow = null)
    {
        var start = new Uri(Host + path);
        var address = start;
        var rows = new List<T>();
        var visited = new HashSet<Uri>();
        for (var number = 0; number < pageLimit; number++)
        {
            if (!AllowedPage(start, address, repositoryId) || !visited.Add(address))
            {
                return new(rows, "invalidPagination");
            }

            var reply = await ReadPageAsync(client, token, address, parse, cancellationToken);
            if (reply.Data is not { } data)
            {
                return new(rows, reply.Status);
            }

            rows.AddRange(data);
            if (reply.Next is null || pastWindow?.Invoke(data) == true)
            {
                return new(rows, "ok");
            }
            address = reply.Next;
        }

        return new(rows, "pageLimit");
    }

    private async Task<PageReply<T>> ReadPageAsync<T>(HttpClient client, string token, Uri address,
        Func<JsonElement, T> parse, CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (now < _retryAt)
        {
            return new(null, BackoffStatus ?? "rateLimited", null);
        }
        if (_remainingRequests <= 0 || clock.GetElapsedTime(_started) > TimeSpan.FromSeconds(70))
        {
            return new(null, "requestBudget", null);
        }

        var key = address.AbsoluteUri;
        _pages.TryGetValue(key, out var cached);
        if (cached?.Data is not T)
        {
            cached = null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("BQ-Operations-Center", "1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (cached?.ETag is { } tag)
        {
            request.Headers.IfNoneMatch.Add(tag);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            _remainingRequests--;
            Requests++;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                Revalidated++;
                _pages[key] = cached with { UsedAt = now };
                return new((T)cached.Data, "ok", cached.Next);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new(null, await FailureAsync(response, now, timeout.Token), null);
            }

            using var body = await ReadJsonAsync(response.Content, MaximumBodyBytes, timeout.Token);
            var projected = parse(body.RootElement);
            var next = NextAddress(response, address);
            if (response.Headers.ETag is { } etag)
            {
                if (_pages.Count >= MaxCachedPages && !_pages.ContainsKey(key))
                {
                    _pages.Remove(_pages.MinBy(item => item.Value.UsedAt).Key!);
                }
                _pages[key] = new(projected, etag, next, now);
            }
            else
            {
                _pages.Remove(key);
            }
            _rateLimitFailures = 0;
            return new(projected, "ok", next);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            SetBackoff(now.AddMinutes(1), "unreachable");
            return new(null, "unreachable", null);
        }
        catch (HttpRequestException)
        {
            SetBackoff(now.AddMinutes(1), "unreachable");
            return new(null, "unreachable", null);
        }
        catch (IOException)
        {
            SetBackoff(now.AddMinutes(1), "unreachable");
            return new(null, "unreachable", null);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return new(null, "invalidResponse", null);
        }
    }

    private async Task<string> FailureAsync(HttpResponseMessage response, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var reset = Header(response.Headers, "X-RateLimit-Remaining") == "0"
            ? UnixTime(Header(response.Headers, "X-RateLimit-Reset")) : null;
        var retry = response.Headers.RetryAfter?.Date ??
            (response.Headers.RetryAfter?.Delta is { } delta ? now + delta : null);
        if (status == HttpStatusCode.TooManyRequests ||
            status == HttpStatusCode.Forbidden && (retry is not null || reset is not null ||
                await IsRateLimitMessageAsync(response.Content, cancellationToken)))
        {
            _rateLimitFailures = Math.Min(5, _rateLimitFailures + 1);
            var fallback = now.AddMinutes(Math.Pow(2, _rateLimitFailures - 1));
            var until = retry is { } retryAt && reset is { } resetAt ? (retryAt > resetAt ? retryAt : resetAt) :
                retry ?? reset ?? fallback;
            SetBackoff(until > now ? until : now.AddMinutes(1), "rateLimited");
            return "rateLimited";
        }

        if (status == HttpStatusCode.Unauthorized)
        {
            SetBackoff(now.AddMinutes(15), "invalidCredential");
            return "invalidCredential";
        }
        if ((int)status >= 500)
        {
            SetBackoff(retry is { } retryAt && retryAt > now ? retryAt : now.AddMinutes(1), "unreachable");
            return "unreachable";
        }
        return status switch
        {
            HttpStatusCode.Forbidden => "forbidden",
            HttpStatusCode.NotFound => "notFound",
            HttpStatusCode.Conflict => "emptyOrConflict",
            HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or
                HttpStatusCode.PermanentRedirect => "moved",
            _ => "requestRejected"
        };
    }

    private void SetBackoff(DateTimeOffset until, string status)
    {
        _retryAt = until;
        BackoffStatus = status;
    }

    private static async Task<bool> IsRateLimitMessageAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            using var body = await ReadJsonAsync(content, 8192, cancellationToken);
            var message = TelemetryHttp.String(body.RootElement, "message");
            return message?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            return false;
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpContent content, int sizeLimit,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > sizeLimit)
        {
            throw new InvalidDataException("GitHub response exceeds the size limit.");
        }

        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int size;
        while ((size = await input.ReadAsync(chunk, cancellationToken)) != 0)
        {
            if (buffer.Length + size > sizeLimit)
            {
                throw new InvalidDataException("GitHub response exceeds the size limit.");
            }
            buffer.Write(chunk, 0, size);
        }

        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    internal static bool AllowedPage(Uri first, Uri address, long repositoryId)
    {
        if (address.Scheme != Uri.UriSchemeHttps || address.Host != "api.github.com" ||
            !address.IsDefaultPort || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
        {
            return false;
        }

        if (address.AbsolutePath.Equals(first.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // GitHub's documented Link URLs can use the numeric repository alias for the same route.
        var parts = first.AbsolutePath.Split('/', 5);
        return parts.Length == 5 && repositoryId > 0 && address.AbsolutePath.Equals(
            $"/repositories/{repositoryId.ToString(CultureInfo.InvariantCulture)}/{parts[4]}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static Uri? NextAddress(HttpResponseMessage response, Uri address)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }

        foreach (var link in values.SelectMany(value => value.Split(',')))
        {
            if (!link.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int start = link.IndexOf('<');
            int end = link.IndexOf('>');
            if (start < 0 || end <= start || !Uri.TryCreate(address, link[(start + 1)..end], out var next))
            {
                throw new InvalidDataException("GitHub returned an invalid next-page link.");
            }
            return next;
        }
        return null;
    }

    private static string? Header(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static DateTimeOffset? UnixTime(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
        seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    private sealed record Page(object Data, EntityTagHeaderValue ETag, Uri? Next, DateTimeOffset UsedAt);
    private sealed record PageReply<T>(T? Data, string Status, Uri? Next);
}

internal sealed record GitHubPart<T>(T? Data, string Status) where T : class;
internal sealed record GitHubCollection<T>(IReadOnlyList<T> Items, string Status)
{
    public bool Complete => Status == "ok";
}
