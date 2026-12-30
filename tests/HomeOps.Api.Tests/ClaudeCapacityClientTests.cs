using System.Text.Json;
using HomeOps.Api.Operations;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class ClaudeCapacityClientTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 12, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ProjectsVerifiedWindowsAndPersonalCreditMetadataOnly()
    {
        var sample = Project("""
            {"behaviors":null,"rate_limits_available":true,"session":{"model_usage":{},"total_api_duration_ms":0,"total_cost_usd":0},
             "rate_limits":{"model_scoped":[],
                "five_hour":{"utilization":63,"resets_at":"2027-01-12T18:00:00.123456+00:00"},
                "seven_day":{"utilization":23,"resets_at":"2027-01-16T16:00:00.123456+00:00"},
                "seven_day_oauth_apps":null,"seven_day_opus":null,"arbitrary-client-project":"secret-project",
                "extra_usage":{"is_enabled":true,"monthly_limit":1500,"used_credits":180,"utilization":12,"currency":"EUR"}}}
            """);

        Assert.Equal(Now, sample.ReceivedAt);
        Assert.Collection(sample.Windows,
            shortWindow =>
            {
                Assert.Equal("five_hour", shortWindow.Id);
                Assert.Equal(63m, shortWindow.UsedPercent);
                Assert.Equal(37m, shortWindow.RemainingPercent);
                Assert.Equal(300, shortWindow.WindowMinutes);
                Assert.Equal("active", shortWindow.Status);
            },
            longWindow =>
            {
                Assert.Equal("seven_day", longWindow.Id);
                Assert.Equal(77m, longWindow.RemainingPercent);
                Assert.Equal(10080, longWindow.WindowMinutes);
                Assert.Equal(DateTimeOffset.Parse("2027-01-16T16:00:00.123456+00:00"), longWindow.ResetsAt);
            });
        Assert.Equal(new ClaudeExtraUsage(true, 180, 1500, 12m, "EUR"), sample.ExtraUsage);
        Assert.DoesNotContain("secret-project", JsonSerializer.Serialize(sample));
    }

    [Fact]
    public void DoesNotInventUseOrActivityForMissingWindowAndKeepsZero()
    {
        var sample = Project("""
            {"rate_limits_available":true,"rate_limits":{"model_scoped":[],"five_hour":null,
             "seven_day":{"utilization":0,"resets_at":"2027-01-12T12:00:00+00:00"}}}
            """);
        Assert.Equal("unavailable", sample.Windows[0].Status);
        Assert.Null(sample.Windows[0].UsedPercent);
        Assert.Null(sample.Windows[0].RemainingPercent);
        Assert.Equal("expired", sample.Windows[1].Status);
        Assert.Equal(0m, sample.Windows[1].UsedPercent);
        Assert.Equal(100m, sample.Windows[1].RemainingPercent);
    }

    [Fact]
    public void OnlyKnownScopedMetersAreExposedAndInvalidNumbersAreNeverClamped()
    {
        var sample = Project("""
            {"rate_limits_available":true,"rate_limits":{
              "model_scoped":[{"display_name":"Claude Sonnet","utilization":25},
                               {"display_name":"Confidential Custom Model","utilization":2}],
              "five_hour":{"utilization":101,"resets_at":"2027-01-12T18:00:00Z"},
              "seven_day":{"utilization":1,"resets_at":"2027-01-16T16:00:00"},
              "seven_day_sonnet":{"utilization":39},
              "extra_usage":{"is_enabled":false,"monthly_limit":-1,"used_credits":0,"utilization":-2,"currency":"SECRET"}}}
            """);
        Assert.Equal("unavailable", sample.Windows[0].Status);
        Assert.Null(sample.Windows[0].UsedPercent);
        Assert.Equal("reported", sample.Windows[1].Status);
        Assert.Null(sample.Windows[1].ResetsAt);
        var scoped = Assert.Single(sample.Windows.Skip(2));
        Assert.Equal("seven_day_sonnet", scoped.Id);
        Assert.Equal("Sonnet", scoped.Label);
        Assert.Equal(25m, scoped.UsedPercent);
        Assert.Equal(new ClaudeExtraUsage(false, 0, null, null, null), sample.ExtraUsage);
        Assert.DoesNotContain("Confidential", JsonSerializer.Serialize(sample));
    }

    [Theory]
    [InlineData("{\"rate_limits_available\":false}", "no_meter_data", false)]
    [InlineData("{\"rate_limits_available\":true,\"rate_limits\":{}}", "freshness_unconfirmed", false)]
    [InlineData("{\"rate_limits_available\":true,\"rate_limits\":{\"model_scoped\":null}}", "freshness_unconfirmed", false)]
    [InlineData("{\"behaviors\":{}}", "unexpected_behavior_data", true)]
    [InlineData("{\"session\":{\"total_api_duration_ms\":1}}", "possible_model_activity", true)]
    [InlineData("{\"session\":{\"model_usage\":{\"sensitive\":{}}}}", "possible_model_activity", true)]
    public void RejectsUnverifiedOrUnexpectedPayloads(string json, string reason, bool halt)
    {
        var error = Assert.Throws<ClaudeCapacityException>(() => Project(json));
        Assert.Equal(reason, error.Reason);
        Assert.Equal(halt, error.HaltUntilRestart);
    }

    [Fact]
    public void ProtocolUsesOnlyOneControlRequestAndRejectsDuplicatesOrPostReplyActivity()
    {
        using var request = JsonDocument.Parse(ClaudeCapacityClient.UsageRequest);
        Assert.Equal("control_request", request.RootElement.GetProperty("type").GetString());
        Assert.Equal("get_usage", request.RootElement.GetProperty("request").GetProperty("subtype").GetString());
        Assert.True(request.RootElement.GetProperty("request").GetProperty("skip_behaviors").GetBoolean());

        var protocol = new ClaudeCapacityClient.UsageProtocol(new TestTimeProvider());
        Assert.False(protocol.Accept("""{"type":"system","subtype":"ui_invalidate"}"""));
        const string response = """
            {"type":"control_response","response":{"request_id":"homeops-capacity","subtype":"success",
             "response":{"rate_limits_available":true,"rate_limits":{"model_scoped":[]}}}}
            """;
        Assert.True(protocol.Accept(response));
        Assert.Equal(Now, protocol.Complete().ReceivedAt);
        Assert.True(Assert.Throws<ClaudeCapacityException>(() => protocol.Accept(response)).HaltUntilRestart);
        Assert.Equal("possible_model_activity", Assert.Throws<ClaudeCapacityException>(() =>
            protocol.Accept("""{"type":"assistant","body":"hidden-text"}""")).Reason);
    }

    [Theory]
    [InlineData("{\"type\":\"control_response\",\"response\":{\"request_id\":\"homeops-capacity\",\"subtype\":\"error\",\"error\":\"429 hidden-text\"}}", "throttled", false)]
    [InlineData("{\"type\":\"system\",\"subtype\":\"hook_started\",\"data\":\"hidden-text\"}", "unexpected_protocol", true)]
    [InlineData("hidden-text", "unexpected_protocol", true)]
    public void ProtocolErrorsHaveOnlyApprovedDiagnostics(string frame, string reason, bool halt)
    {
        var protocol = new ClaudeCapacityClient.UsageProtocol(new TestTimeProvider());
        var error = Assert.Throws<ClaudeCapacityException>(() => protocol.Accept(frame));
        Assert.Equal(reason, error.Reason);
        Assert.Equal(halt, error.HaltUntilRestart);
        Assert.DoesNotContain("hidden-text", error.Message);
    }

    [Fact]
    public async Task BoundsStreamReadsBeforeHandingOffOversizedLinesOrFrameCounts()
    {
        var oversized = new StringReader(new string('x', 32 * 1024 + 1));
        var error = await Assert.ThrowsAsync<ClaudeCapacityException>(() =>
            ClaudeCapacityClient.ReadBoundedLinesAsync(oversized, _ => throw new InvalidOperationException(), default));
        Assert.Equal("protocol_output_limit", error.Reason);
        Assert.True(error.HaltUntilRestart);
        var extraFrames = new StringReader(string.Concat(Enumerable.Repeat("{}\n", 49)));
        var frames = 0;
        await Assert.ThrowsAsync<ClaudeCapacityException>(() =>
            ClaudeCapacityClient.ReadBoundedLinesAsync(extraFrames, _ => frames++, default));
        Assert.Equal(48, frames);
    }

    [Fact]
    public async Task InvalidExecutableFailsBeforeStartingAChild()
    {
        var client = new ClaudeCapacityClient(Options.Create(new OperationsOptions
        {
            ClaudeCapacity = new ClaudeCapacityOptions { ExecutablePath = "not-an-absolute-executable" }
        }), new TestTimeProvider());
        var error = await Assert.ThrowsAsync<ClaudeCapacityException>(() => client.ReadAsync(default));
        Assert.Equal("invalid_executable_path", error.Reason);
        Assert.True(error.HaltUntilRestart);
    }

    [Fact]
    public void PreflightRequiresThePinnedVersionAndNativeTeamAuthentication()
    {
        var expected = new ClaudeCapacityOptions().ExpectedVersion;
        ClaudeCapacityClient.VerifyVersion("2.1.358 (Claude Code)", expected);
        Assert.True(Assert.Throws<ClaudeCapacityException>(() =>
            ClaudeCapacityClient.VerifyVersion("2.1.359 (Claude Code)", expected)).HaltUntilRestart);
        ClaudeCapacityClient.VerifyAuthentication("""
            {"loggedIn":true,"apiProvider":"firstParty","authMethod":"claude.ai","subscriptionType":"team"}
            """, Now);
        const string expired = """
            {"loggedIn":true,"apiProvider":"firstParty","authMethod":"claude.ai","subscriptionType":"team",
             "loginExpiresAt":"2027-01-12T12:00:00Z"}
            """;
        var error = Assert.Throws<ClaudeCapacityException>(() => ClaudeCapacityClient.VerifyAuthentication(expired, Now));
        Assert.Equal("authentication_error", error.Reason);
        Assert.False(error.HaltUntilRestart);
    }

    [Theory]
    [InlineData("ANTHROPIC_BASE_URL")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("https_proxy")]
    public void PreflightDeclinesRoutingAndAuthenticationOverrides(string name)
    {
        ClaudeCapacityClient.VerifyNativeEnvironment(["USERPROFILE", "CLAUDE_CONFIG_DIR"]);
        var error = Assert.Throws<ClaudeCapacityException>(() => ClaudeCapacityClient.VerifyNativeEnvironment([name]));
        Assert.Equal("native_environment_override", error.Reason);
        Assert.True(error.HaltUntilRestart);
    }

    private static ClaudeCapacitySample Project(string text)
    {
        using var document = JsonDocument.Parse(text);
        return ClaudeCapacityClient.Project(document.RootElement, Now);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
