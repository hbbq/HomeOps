using System.IO;
using System.Text;
using System.Text.Json;
using HomeOps.Api.Displays.Physical;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class DisplayCastTransportTests
{
    [Fact]
    public async Task ReplyKeepsExactIdentifiersAndAcceptsWindowsNewline()
    {
        using var pipe = Pipe("""{"id":4,"outcome":"ok","state":"active","appId":"5C3F0A3C","sessionId":"exact-session"}""" + "\r\n");

        var reply = await DisplayCastTransport.ReadReplyAsync(pipe, 4, CancellationToken.None);

        Assert.Equal(new CastReply("ok", "active", "5C3F0A3C", "exact-session"), reply);
    }

    [Theory]
    [InlineData("""{"id":2,"outcome":"ok","state":"idle"}""")]
    [InlineData("""{"id":4,"outcome":"unexpected","state":"idle"}""")]
    [InlineData("""{"id":4,"outcome":"ok","state":"unexpected"}""")]
    [InlineData("""{"id":4,"outcome":"ok","state":"active","appId":"5C3F0A3C"}""")]
    [InlineData("""{"id":4,"outcome":"ok","state":"active","appId":"5C3F0A3C","sessionId":"line\nbreak"}""")]
    public async Task RejectsUnsafeOrUncorrelatedReplies(string reply)
    {
        using var pipe = Pipe(reply + "\n");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DisplayCastTransport.ReadReplyAsync(pipe, 4, CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"id":"4","outcome":"ok","state":"idle"}""")]
    [InlineData("""{"id":4,"outcome":"ok"}""")]
    [InlineData("""{"id":4,"outcome":"ok","state":"idle","state":"active"}""")]
    [InlineData("""{"id":4,"outcome":"ok","state":"idle","extra":"untrusted Cast data"}""")]
    public async Task RejectsInvalidJsonShapes(string reply)
    {
        using var pipe = Pipe(reply + "\n");

        await Assert.ThrowsAsync<JsonException>(() => DisplayCastTransport.ReadReplyAsync(pipe, 4, CancellationToken.None));
    }

    [Fact]
    public async Task BoundsAndRequiresExactlyOneCompleteFrame()
    {
        const string frame = "{\"id\":4,\"outcome\":\"ok\",\"state\":\"idle\"}";
        using var oversized = Pipe(new string(' ', 2049) + frame + "\n");
        using var unsolicited = Pipe(frame + "\n" + frame + "\n");
        using var truncated = Pipe(frame);

        await Assert.ThrowsAsync<InvalidDataException>(() => DisplayCastTransport.ReadReplyAsync(oversized, 4, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => DisplayCastTransport.ReadReplyAsync(unsolicited, 4, CancellationToken.None));
        await Assert.ThrowsAsync<EndOfStreamException>(() => DisplayCastTransport.ReadReplyAsync(truncated, 4, CancellationToken.None));
    }

    [Fact]
    public void RequiresAbsoluteInterpreterAndExplicitStableIdentity()
    {
        var settings = new PhysicalDisplayControllerOptions();
        Assert.False(settings.Enabled);
        Assert.False(settings.IsValid());

        settings.PythonPath = Path.GetFullPath("python");
        settings.ReceiverId = Guid.NewGuid().ToString();
        settings.ReceiverName = "Office display";
        Assert.True(settings.IsValid());
        settings.PythonPath = "python";
        Assert.False(settings.IsValid());
        settings.PythonPath = Path.GetFullPath("python");
        settings.ReceiverId = Guid.Empty.ToString();
        Assert.False(settings.IsValid());
    }

    private static MemoryStream Pipe(string text) => new(Encoding.UTF8.GetBytes(text));
}
