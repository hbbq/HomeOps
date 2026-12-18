using System.Text.Json;
using HomeOps.Api.Acquisition;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class SmartThingsLocalParserTests
{
    private static readonly Guid DeviceId = Guid.Parse("5c42957c-455b-49dd-aed8-1c8022605e9f");
    private static readonly DateTimeOffset Receipt = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NormalizesTemperatureAndPreservesWireIdentityAndTimestamps()
    {
        var data = Envelope($$$"""
            hub emitting event {{{DeviceId}}}: {"component_id":"main","capability_id":"temperatureMeasurement","attribute_id":"temperature","state":{"value":23.42,"unit":"C"}}
            """);

        var result = Assert.IsType<SmartThingsStreamEvent>(SmartThingsLocalParser.Parse("message", data, Receipt));

        Assert.Equal("measurement", result.Kind);
        Assert.Equal(DeviceId, result.DeviceId);
        Assert.Equal("main/temperatureMeasurement/temperature", result.PointKey);
        Assert.Equal(23.42m, result.Value);
        Assert.Equal("C", result.Unit);
        Assert.Equal(Receipt, result.At);
        Assert.Equal(Receipt.AddSeconds(-1), result.ReportedAt);
        Assert.Equal(TimeSpan.Zero, result.ReportedAt?.Offset);
    }

    [Theory]
    [InlineData("motionSensor", "motion", "active", 1)]
    [InlineData("motionSensor", "motion", "Inactive", 0)]
    [InlineData("contactSensor", "contact", "open", 1)]
    [InlineData("contactSensor", "contact", "closed", 0)]
    public void NormalizesBooleanZigbeeReports(string capability, string attribute, string state, int expected)
    {
        var data = Envelope($$$"""
            <ZigbeeDevice: {{{DeviceId}}} [0000] (Sensor)> emitting event: {"component_id":"other","capability_id":"{{{capability}}}","attribute_id":"{{{attribute}}}","state":{"value":"{{{state}}}"}}
            """, timestamp: "invalid");

        var result = Assert.IsType<SmartThingsStreamEvent>(SmartThingsLocalParser.Parse("message", data, Receipt));

        Assert.Equal("measurement", result.Kind);
        Assert.Equal($"other/{capability}/{attribute}", result.PointKey);
        Assert.Equal(expected, result.Value);
        Assert.Null(result.ReportedAt);
    }

    [Fact]
    public void SkipsControlsAndUnrelatedLogsAndClassifiesMalformedAndUnsupportedEmits()
    {
        Assert.Null(SmartThingsLocalParser.Parse("CONTROL_EVENT", "control", Receipt));
        Assert.Null(SmartThingsLocalParser.Parse("message", Envelope("ordinary driver log"), Receipt));
        Assert.Equal("parse-error", SmartThingsLocalParser.Parse("message", "invalid JSON", Receipt)?.Kind);
        Assert.Equal("parse-error", SmartThingsLocalParser.Parse("message", Envelope($"hub emitting event {DeviceId}: {{}}"), Receipt)?.Kind);
        var switchData = Envelope($$$"""
            hub emitting event {{{DeviceId}}}: {"component_id":"main","capability_id":"switch","attribute_id":"switch","state":{"value":"off"}}
            """);
        Assert.Equal("unsupported", SmartThingsLocalParser.Parse("message", switchData, Receipt)?.Kind);
    }

    private static string Envelope(string message, string timestamp = "2026-12-18T12:59:59+01:00") =>
        JsonSerializer.Serialize(new { message, timestamp });
}
