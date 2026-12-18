using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomeOps.Api.Acquisition;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class SmartThingsLocalStreamTests
{
    private const string Pin = "c902dd552a318d89de879b329d47e2ad372f707a4a52134f98288e572fb89f4c";

    [Fact]
    public void EndpointIsFixedToPinnedHttpsAndTheLocalLogsPath()
    {
        var (endpoint, pin) = SmartThingsLocalStream.ReadEndpoint(new()
        {
            HubAddress = "192.168.1.2",
            HubCertificateSha256 = Pin
        });

        Assert.Equal("https://192.168.1.2:9495/drivers/logs", endpoint.AbsoluteUri);
        Assert.Equal(Convert.FromHexString(Pin), pin);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("172.15.0.1")]
    [InlineData("1.2.3.4")]
    [InlineData("hub.local")]
    [InlineData("192.168.1.2:9495")]
    [InlineData("::ffff:192.168.1.2")]
    public void RejectsNonPrivateOrNonIpv4Endpoints(string address) =>
        Assert.Throws<SmartThingsLocalConfigurationException>(() => SmartThingsLocalStream.ReadEndpoint(new()
        {
            HubAddress = address,
            HubCertificateSha256 = Pin
        }));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-pin")]
    public void RejectsInvalidPins(string pin) =>
        Assert.Throws<SmartThingsLocalConfigurationException>(() => SmartThingsLocalStream.ReadEndpoint(new()
        {
            HubAddress = "10.0.0.2",
            HubCertificateSha256 = pin
        }));

    [Fact]
    public void PinValidationRequiresMatchingLeafAndValidDates()
    {
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=SmartThings test", key, HashAlgorithmName.SHA256);
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        var pin = cert.GetCertHash(HashAlgorithmName.SHA256);

        Assert.True(SmartThingsLocalStream.MatchesCertificate(cert, pin, now));
        Assert.False(SmartThingsLocalStream.MatchesCertificate(cert, pin, now.AddDays(-2)));
        Assert.False(SmartThingsLocalStream.MatchesCertificate(cert, pin, now.AddDays(2)));
        Assert.False(SmartThingsLocalStream.MatchesCertificate(cert, Convert.FromHexString(Pin), now));
        Assert.False(SmartThingsLocalStream.MatchesCertificate(null, pin, now));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public async Task FrameLimitResetsAtSseBlankLines(string newline)
    {
        var data = new string('x', 150_000);
        var frame = $"data: {data}{newline}{newline}";
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(frame + frame));
        using var bounded = new SmartThingsLocalStream.BoundedSseStream(source);
        var count = 0;
        await foreach (var item in SseParser.Create(bounded).EnumerateAsync())
        {
            Assert.Equal(data, item.Data);
            count++;
        }

        Assert.Equal(2, count);
    }

    [Fact]
    public async Task FrameLimitRejectsOversizedUnterminatedFrames()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("data: " + new string('x', 300_000)));
        using var bounded = new SmartThingsLocalStream.BoundedSseStream(source);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in SseParser.Create(bounded).EnumerateAsync())
            {
            }
        });
    }
}
