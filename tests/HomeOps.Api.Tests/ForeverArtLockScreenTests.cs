using System.Net.Http.Json;
using System.Security.Cryptography;
using HomeOps.Api.Displays;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ForeverArtLockScreenTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory().FullName;
    private readonly Feed feed = new();
    private int calls;
    private bool fail;

    private ForeverArtLockScreen Create(bool enabled = true) => new(enabled, directory, (path, _) =>
    {
        calls++;
        if (fail) throw new InvalidOperationException("Windows rejected image");
        Assert.Equal(feed.Image, File.ReadAllBytes(path));
        return Task.CompletedTask;
    });

    [Fact]
    public async Task PersistsSuccessAcrossRestartsAndBoundsCache()
    {
        using var client = new HttpClient(feed);
        await Create(false).PollAsync(client, default);
        Assert.Empty(feed.Requests);
        var worker = Create();
        await worker.PollAsync(client, default);
        var updated = worker.Status.LastUpdateUtc;
        Assert.NotNull(updated);
        await worker.PollAsync(client, default);
        worker = Create();
        await worker.PollAsync(client, default);
        Assert.Equal(updated, worker.Status.LastUpdateUtc);
        Assert.Equal(1, calls);
        Assert.Equal(1, feed.Requests.Count(p => p.StartsWith("/api/image/")));
        for (var generation = 2; generation <= 4; generation++)
        {
            feed.Generation = generation;
            await worker.PollAsync(client, default);
        }
        Assert.Equal(4, calls);
        Assert.Equal(4, worker.Status.LastAppliedGeneration);
        Assert.Equal(2, Directory.GetFiles(directory, "*.png").Length);
    }

    [Fact]
    public async Task RejectsFailuresAndRetriesWithoutAdvancingState()
    {
        using var client = new HttpClient(feed);
        var worker = Create();
        await worker.PollAsync(client, default);
        feed.Generation++;
        foreach (var problem in new[] { "offline", "failed", "checksum", "invalid" })
        {
            feed.Problem = problem;
            await worker.PollAsync(client, default);
            Assert.NotNull(worker.Status.LastError);
            Assert.Equal(1, worker.Status.LastAppliedGeneration);
            Assert.Equal(1, calls);
        }
        feed.Problem = null;
        fail = true;
        await worker.PollAsync(client, default);
        Assert.Equal(2, worker.Status.LatestAvailableGeneration);
        Assert.Equal(1, worker.Status.LastAppliedGeneration);
        Assert.Equal("Windows rejected image", worker.Status.LastError);
        fail = false;
        await worker.PollAsync(client, default);
        Assert.Null(worker.Status.LastError);
        Assert.Equal(2, worker.Status.LastAppliedGeneration);
    }

    private sealed class Feed : HttpMessageHandler
    {
        public int Generation = 1;
        public string? Problem;
        public List<string> Requests = [];
        public byte[] Image => Problem == "invalid" ? [0] : [137, 80, 78, 71, 13, 10, 26, 10, (byte)Generation];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://127.0.0.1:54140", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Requests.Add(request.RequestUri.AbsolutePath);
            if (Problem == "offline") throw new HttpRequestException();
            var id = Generation.ToString("x32");
            var head = new { id, sequence = Generation, worldId = "forever-art",
                status = Problem == "failed" ? "failed" : "success",
                hash = Problem == "checksum" ? "bad" : Convert.ToHexString(SHA256.HashData(Image)) };
            return Task.FromResult(new HttpResponseMessage
            {
                Content = Requests.Last() switch
                {
                    "/api/status" => JsonContent.Create(new { head }),
                    var path when path == "/api/image/" + id => new ByteArrayContent(Image),
                    _ => throw new InvalidOperationException()
                }
            });
        }
    }

    public void Dispose() => Directory.Delete(directory, true);
}
