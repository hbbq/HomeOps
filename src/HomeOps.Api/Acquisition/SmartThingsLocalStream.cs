using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomeOps.Api.Data;
using HomeOps.Api.SmartThingsAuth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Acquisition;

public sealed record SmartThingsStreamEvent(
    string Kind, DateTimeOffset At, DateTimeOffset? ExpiresAt = null, Guid? DeviceId = null,
    string? PointKey = null, decimal? Value = null, string? Unit = null, DateTimeOffset? ReportedAt = null);

public sealed class SmartThingsLocalConfigurationException(string message) : InvalidOperationException(message);
public sealed class SmartThingsLocalAuthorizationException(string message) : InvalidOperationException(message);

public sealed class SmartThingsLocalStream(
    IOptions<SmartThingsOptions> options,
    SmartThingsTokenProvider tokenProvider,
    IDbContextFactory<HomeOpsDbContext> dbContextFactory,
    TimeProvider clock)
{
    public async Task RunAsync(Func<SmartThingsStreamEvent, Task> publish, CancellationToken token)
    {
        var settings = options.Value;
        var (endpoint, pin) = ReadEndpoint(settings);
        if (!string.Equals(settings.AuthenticationMode, "OAuth", StringComparison.OrdinalIgnoreCase))
            throw new SmartThingsAuthorizationRequiredException("The SmartThings local stream requires renewable OAuth authorization.");

        var certificateRejected = false;
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                var accepted = MatchesCertificate(certificate, pin, clock.GetUtcNow());
                certificateRejected = !accepted;
                return accepted;
            }
        }) { Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)) };

        var accessToken = await GetTokenAsync(null, token);
        try
        {
            if (!await RunSessionAsync(client, endpoint, accessToken, publish, token))
                return;

            accessToken = await GetTokenAsync(accessToken, token);
            if (await RunSessionAsync(client, endpoint, accessToken, publish, token))
                throw new SmartThingsAuthorizationRequiredException("The SmartThings hub rejected the renewed authorization.");
        }
        catch (HttpRequestException) when (certificateRejected)
        {
            throw new SmartThingsLocalConfigurationException("The SmartThings hub certificate failed pin or date validation.");
        }
    }

    private async Task<string> GetTokenAsync(string? rejectedToken, CancellationToken token)
    {
        try
        {
            return rejectedToken is null
                ? await tokenProvider.GetAccessTokenAsync(token)
                : await tokenProvider.RefreshAfterUnauthorizedAsync(rejectedToken, token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            throw new SmartThingsLocalAuthorizationException("Could not renew the SmartThings OAuth access token.");
        }
    }

    // Returns true only for an authorization rejection before any frames were received.
    private async Task<bool> RunSessionAsync(HttpClient client, Uri endpoint, string accessToken,
        Func<SmartThingsStreamEvent, Task> publish, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Any(char.IsWhiteSpace))
            throw new SmartThingsAuthorizationRequiredException("The SmartThings local stream has no usable access token.");

        var expiresAt = await ReadExpiryAsync(token);
        await publish(new("authorized", clock.GetUtcNow(), ExpiresAt: expiresAt));
        var renewalIn = expiresAt - clock.GetUtcNow() -
            TimeSpan.FromMinutes(Math.Max(0, options.Value.RefreshSkewMinutes));
        if (renewalIn <= TimeSpan.Zero)
            return false;

        // Timer due times are limited to roughly 49 days.
        using var renewal = new CancellationTokenSource(
            TimeSpan.FromTicks(Math.Min(renewalIn.Ticks, TimeSpan.FromDays(30).Ticks)), clock);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token, renewal.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, session.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return true;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"SmartThings hub returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SmartThings hub did not return an event stream.");

            await publish(new("connected", clock.GetUtcNow()));
            await using var stream = await response.Content.ReadAsStreamAsync(session.Token);
            using var idle = new CancellationTokenSource();
            await using var idleTimer = clock.CreateTimer(
                _ => idle.Cancel(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(session.Token, idle.Token);
            using var bounded = new BoundedSseStream(stream, idleTimer);
            try
            {
                await foreach (var item in SseParser.Create(bounded).EnumerateAsync(read.Token))
                {
                    var at = clock.GetUtcNow();
                    await publish(new("frame", at));
                    if (SmartThingsLocalParser.Parse(item.EventType, item.Data, at) is { } parsed)
                        await publish(parsed);
                }
            }
            catch (OperationCanceledException) when (idle.IsCancellationRequested && !session.IsCancellationRequested)
            {
                throw new TimeoutException("The SmartThings hub stopped sending event stream data.");
            }
        }
        catch (OperationCanceledException) when (renewal.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // End the session so its caller can obtain a fresh token before reconnecting.
        }

        return false;
    }

    private async Task<DateTimeOffset> ReadExpiryAsync(CancellationToken token)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(token);
        var expiresAt = await db.SmartThingsAuthorizations
            .Where(authorization => authorization.Id == 1 && !authorization.RequiresReauthorization)
            .Select(authorization => (DateTimeOffset?)authorization.AccessTokenExpiresAt)
            .SingleOrDefaultAsync(token);
        return expiresAt ?? throw new SmartThingsAuthorizationRequiredException("The SmartThings OAuth authorization is unavailable.");
    }

    internal static (Uri Endpoint, byte[] Pin) ReadEndpoint(SmartThingsOptions settings)
    {
        if (!IPAddress.TryParse(settings.HubAddress, out var address) ||
            address.GetAddressBytes() is not ([10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]) ||
            !string.Equals(address.ToString(), settings.HubAddress, StringComparison.Ordinal))
        {
            throw new SmartThingsLocalConfigurationException("A private IPv4 address is required for the SmartThings hub.");
        }

        if (settings.HubCertificateSha256 is not { Length: 64 } pin || !pin.All(Uri.IsHexDigit))
            throw new SmartThingsLocalConfigurationException("A SHA-256 certificate pin is required for the SmartThings hub.");

        return (new Uri($"https://{address}:9495/drivers/logs"), Convert.FromHexString(pin));
    }

    internal static bool MatchesCertificate(X509Certificate2? certificate, byte[] pin, DateTimeOffset now) =>
        certificate is not null &&
        now.UtcDateTime >= certificate.NotBefore.ToUniversalTime() &&
        now.UtcDateTime < certificate.NotAfter.ToUniversalTime() &&
        CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), pin);

    // Cap the bytes the framework parser can accumulate before an SSE blank line.
    internal sealed class BoundedSseStream(Stream inner, ITimer? idleTimer = null) : Stream
    {
        private const int MaxFrameBytes = 256 * 1024;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
        private int frameBytes;
        private bool hasLineContent;
        private bool afterCarriageReturn;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            CheckFrameSize(buffer.AsSpan(offset, read));
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            idleTimer?.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
            try
            {
                var read = await inner.ReadAsync(buffer, cancellationToken);
                CheckFrameSize(buffer.Span[..read]);
                return read;
            }
            finally
            {
                idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        private void CheckFrameSize(ReadOnlySpan<byte> bytes)
        {
            foreach (var current in bytes)
            {
                if (++frameBytes > MaxFrameBytes)
                    throw new InvalidDataException("A SmartThings event stream frame exceeded the size limit.");

                if (current == '\n' && afterCarriageReturn)
                {
                    afterCarriageReturn = false;
                    continue;
                }

                afterCarriageReturn = current == '\r';
                if (current is (byte)'\n' or (byte)'\r')
                {
                    if (!hasLineContent)
                        frameBytes = 0;
                    hasLineContent = false;
                }
                else
                {
                    hasLineContent = true;
                }
            }
        }
    }
}
