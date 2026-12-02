using System.Text;
using HomeOps.Api.Displays.Physical;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AssistantPowerOffProviderTests
{
    private const string Ready = """{"outcome":"ready","authentication":"ready"}""";
    private const string Completed = """{"outcome":"request-completed","authentication":"ready"}""";

    [Fact]
    public async Task AuthenticationCheckDoesNotSubmitAPowerCommand()
    {
        using var input = new MemoryStream();
        using var output = Pipe("""{"outcome":"authenticated","authentication":"ready"}""");

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, null, CancellationToken.None);

        Assert.Equal(new PowerProviderReply("authenticated", "ready"), result);
        Assert.Empty(input.ToArray());
    }

    [Fact]
    public async Task PowerOffSubmitsExactlyOneCommitAfterAuthenticationAndOwnershipCheck()
    {
        using var input = new MemoryStream();
        using var output = Pipe(Ready);
        var guardCalls = 0;

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ =>
        {
            guardCalls++;
            Assert.Equal(output.Length, output.Position);
            Assert.Empty(input.ToArray());
            AppendReply(output, Completed);
            return Task.FromResult(true);
        }, CancellationToken.None);

        Assert.Equal(1, guardCalls);
        Assert.Equal("off\n", Encoding.ASCII.GetString(input.ToArray()));
        Assert.Equal(new PowerProviderReply("request-completed", "ready", Submitted: true), result);
    }

    [Fact]
    public async Task GuardRefusalLeavesHelperWithoutACommit()
    {
        using var input = new MemoryStream();
        using var output = Pipe(Ready);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ => Task.FromResult(false), CancellationToken.None);

        Assert.Equal(new PowerProviderReply("guard-rejected", "ready"), result);
        Assert.Empty(input.ToArray());
    }

    [Theory]
    [InlineData("credential-missing", "missing")]
    [InlineData("credential-unreadable", "unreadable")]
    [InlineData("reauthorization-required", "reauthorization-required")]
    [InlineData("refresh-failed", "unavailable")]
    [InlineData("timeout", "unavailable")]
    [InlineData("dependency-error", "unavailable")]
    [InlineData("credential-write-failed", "unavailable")]
    public async Task AuthenticationFailuresAreBoundedDiagnosticsAndSkipTheGuard(string outcome, string authentication)
    {
        using var input = new MemoryStream();
        using var output = Pipe($$"""{"outcome":"{{outcome}}","authentication":"{{authentication}}"}""");

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ =>
            throw new InvalidOperationException("The ownership guard was unexpectedly called."), CancellationToken.None);

        Assert.Equal(new PowerProviderReply(outcome, authentication), result);
        Assert.Empty(input.ToArray());
    }

    [Theory]
    [InlineData(Completed)]
    [InlineData("""{"outcome":"ready","authentication":"ready","unexpected":"untrusted data"}""")]
    [InlineData("""{"outcome":"ready","authentication":"ready","authentication":"unavailable"}""")]
    [InlineData("""{"outcome":"ready"}""")]
    [InlineData("""{"outcome":"credential-missing","authentication":"ready"}""")]
    [InlineData(Ready + "\n" + Completed)]
    public async Task RejectsUnsafeOrPrematureOutputWithoutCallingTheGuard(string initial)
    {
        using var input = new MemoryStream();
        using var output = Pipe(initial);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ =>
            throw new InvalidOperationException("The ownership guard was unexpectedly called."), CancellationToken.None);

        Assert.Equal(new PowerProviderReply("helper-protocol-error", "unknown"), result);
        Assert.Empty(input.ToArray());
    }

    [Fact]
    public async Task OversizeOutputCannotTriggerOwnershipCheck()
    {
        using var input = new MemoryStream();
        using var output = Pipe(new string(' ', 513) + Ready);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ =>
            throw new InvalidOperationException("The ownership guard was unexpectedly called."), CancellationToken.None);

        Assert.Equal(new PowerProviderReply("helper-protocol-error", "unknown"), result);
        Assert.Empty(input.ToArray());
    }

    [Fact]
    public async Task HelperExitAfterDispatchPreservesUncertainSubmission()
    {
        using var input = new MemoryStream();
        using var output = Pipe(Ready);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ => Task.FromResult(true), CancellationToken.None);

        Assert.Equal(new PowerProviderReply("helper-exited", "ready", Submitted: true), result);
        Assert.Equal("off\n", Encoding.ASCII.GetString(input.ToArray()));
    }

    [Fact]
    public async Task CancellationBeforeDispatchLeavesHelperWithoutACommit()
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new MemoryStream();
        using var output = Pipe(Ready);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ =>
        {
            cancellation.Cancel();
            return Task.FromResult(true);
        }, cancellation.Token);

        Assert.Equal(new PowerProviderReply("cancelled", "ready"), result);
        Assert.Empty(input.ToArray());
    }

    [Fact]
    public async Task CancellationDuringDispatchPreservesUncertainSubmission()
    {
        using var cancellation = new CancellationTokenSource();
        using var output = Pipe(Ready);
        using var input = new InterruptingInput(cancellation);

        var result = await AssistantPowerOffProvider.ExchangeAsync(input, output, _ => Task.FromResult(true), cancellation.Token);

        Assert.Equal(new PowerProviderReply("cancelled", "ready", Submitted: true), result);
        Assert.Empty(input.ToArray());
    }

    private static MemoryStream Pipe(string reply)
    {
        var stream = new MemoryStream();
        AppendReply(stream, reply);
        return stream;
    }

    private static void AppendReply(MemoryStream output, string reply)
    {
        var position = output.Position;
        output.Position = output.Length;
        output.Write(Encoding.UTF8.GetBytes(reply + "\n"));
        output.Position = position;
    }

    private sealed class InterruptingInput(CancellationTokenSource cancellation) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return ValueTask.FromCanceled(cancellationToken);
        }
    }
}
