using System.Net;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class U1M73ProfileTests
{
    private const string FlowCommands = "SM_PRINT_FLOW_CALIBRATE EXTRUDER=0\nSM_PRINT_FLOW_CALIBRATE EXTRUDER=1\n" +
        "SM_PRINT_FLOW_CALIBRATE EXTRUDER=2\nSM_PRINT_FLOW_CALIBRATE EXTRUDER=3\n";

    [Fact]
    public void ReachedProgressUsesExactByteOffsetsAndRecognizesStartupAndFinalization()
    {
        const string first = "\uFEFF; kommentar å\r\n\t M73 P0 R9 ; initial\r\n";
        const string startup = first + FlowCommands + "M73 P3 R9\rSET_PRINT_STATS_INFO CURRENT_LAYER=0\n";
        const string model = startup + "SET_PRINT_STATS_INFO TOTAL_LAYER=89 CURRENT_LAYER=1\r\n";
        const string halfway = model + "N5 M73P50.5 R4*1\n";
        const string gcode = halfway + "PRINT_END\nM73 P100 R0";
        var profile = Assert.IsType<U1M73Profile>(U1M73Profile.Read(Encoding.UTF8.GetBytes(gcode)));

        Assert.Null(profile.ProgressAt(Encoding.UTF8.GetByteCount(first) - 1));
        Assert.Equal(0, profile.ProgressAt(Encoding.UTF8.GetByteCount(first)));
        Assert.Equal(.03, profile.StartupProgress);
        Assert.Equal(.03, profile.ProgressAt(Encoding.UTF8.GetByteCount(halfway) - 1));
        Assert.Equal(.505, profile.ProgressAt(Encoding.UTF8.GetByteCount(halfway)));
        Assert.Equal(Encoding.UTF8.GetByteCount(halfway), profile.EndMacroByte);
        Assert.Equal(1, profile.ProgressAt(Encoding.UTF8.GetByteCount(gcode)));
        Assert.Null(profile.ProgressAt(Encoding.UTF8.GetByteCount(gcode) + 1));
        Assert.True(profile.CallsAllPhysicalFlowHeads);
    }

    [Theory]
    [InlineData("M73 P101")]
    [InlineData("M73 P9 P10")]
    [InlineData("M73 Pabc")]
    [InlineData("M73 P1%")]
    [InlineData("M73 P-1")]
    [InlineData("M73 P2")]  // Regression from the previously reached P5.
    public void MalformedOrRegressingProgressCannotBecomeProvenance(string command)
    {
        var bytes = Encoding.ASCII.GetBytes($"M73 P5\n{command}\nM73 P100\n");
        Assert.Null(U1M73Profile.Read(bytes));
    }

    [Theory]
    [InlineData("SM_PRINT_FLOW_CALIBRATE EXTRUDER=X")]
    [InlineData("SM_PRINT_FLOW_CALIBRATE EXTRUDER=2")]
    [InlineData("SM_PRINT_FLOW_CALIBRATE EXTRUDER=3 FORCE=1")]
    public void AmbiguousOrDuplicateFlowCallsPreventPhysicalHeadInference(string extra)
    {
        var bytes = Encoding.ASCII.GetBytes("M73 P0\n" + FlowCommands + extra +
            "\nSET_PRINT_STATS_INFO CURRENT_LAYER=1\nM73 P100\n");
        var profile = Assert.IsType<U1M73Profile>(U1M73Profile.Read(bytes));
        Assert.False(profile.CallsAllPhysicalFlowHeads);
    }

    [Fact]
    public async Task PlanReadUsesAuthenticatedEscapedGetAndRechecksExactMetadataIdentity()
    {
        const string file = "models/spool guide.gcode";
        var bytes = "M73 P0\nSET_PRINT_STATS_INFO CURRENT_LAYER=1\nM73 P100\n"u8.ToArray();
        var metadata = new U1FileMetadata(file, bytes.Length, 125, "file-id", "SnapmakerOrca", 500,
            20, bytes.Length, null, DateTimeOffset.UnixEpoch);

        using var wire = new PlanTransport(bytes, metadata);
        using var client = new HttpClient(wire);
        var reader = new U1Moonraker(client, new Uri("http://printer.example:7125"), "sample-key");
        Assert.NotNull(await reader.ReadPlanAsync(metadata, default));
        Assert.Equal(["/server/files/gcodes/models/spool%20guide.gcode", "/server/files/metadata?filename=models%2Fspool%20guide.gcode"],
            wire.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedOrShortFileIsRejected(bool changedIdentity)
    {
        var bytes = "M73 P0\nM73 P100\n"u8.ToArray();
        var metadata = new U1FileMetadata("sample.gcode", bytes.Length, 125, "file-id", "SnapmakerOrca", 500,
            20, bytes.Length, null, DateTimeOffset.UnixEpoch);
        using var wire = new PlanTransport(changedIdentity ? bytes : bytes[..^1],
            changedIdentity ? metadata with { Modified = 126 } : metadata);
        using var client = new HttpClient(wire);
        var reader = new U1Moonraker(client, new Uri("http://printer.example:7125"), "sample-key");

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadPlanAsync(metadata, default));
        Assert.Equal(changedIdentity ? 2 : 1, wire.Requests.Count);
    }

    private sealed class PlanTransport(byte[] bytes, U1FileMetadata candidate) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("sample-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Requests.Add(uri.PathAndQuery);
            if (uri.AbsolutePath == "/server/files/metadata")
            {
                var json = JsonSerializer.Serialize(new { result = new
                {
                    filename = candidate.File,
                    size = candidate.Size,
                    modified = candidate.Modified,
                    uuid = candidate.Uuid,
                    slicer = candidate.Slicer,
                    estimated_time = candidate.EstimatedSeconds,
                    layer_count = candidate.Layers,
                    gcode_end_byte = candidate.EndByte
                } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }

            Assert.StartsWith("/server/files/gcodes/", uri.AbsolutePath);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/octet-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
