using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class AttentionRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 0, 30, 0, TimeSpan.Zero);
    private static OperationsSourceSnapshot Current(object data) => new("ready", "online", "fresh",
        Now.AddSeconds(-1), Now, Now, null, data);
    private static AttentionObservation Select(string source, object data, string rule, string entity,
        OperationsSourceOptions? options = null) => AttentionRules.Evaluate(source, Current(data), options ?? new(), Now)
        .Single(o => o.Rule == rule && o.Entity == entity);

    [Theory]
    [InlineData(19, "bad")]
    [InlineData(20, "bad")]
    [InlineData(21, "hold")]
    [InlineData(25, "good")]
    public void BatteryUsesEntityConfirmationAndHysteresis(int value, string signal)
    {
        var confirmed = Now.AddSeconds(-38);
        var point = new OperationsMeasurement(17, "Room", "Battery", "battery", "%", value, Now.AddDays(-8),
            null, false, [], confirmed, Now.AddDays(-8), "confirmed");
        var result = Select("home", new HomeOperationsData([point]), "battery", "17");
        Assert.Equal(confirmed, result.Marker);
        Assert.Equal(signal, result.Signal);
        Assert.Equal(2, result.Samples);
    }

    [Fact]
    public void DistinguishesReadOfExpiredPayloadFromUnreachableProducer()
    {
        var entry = Current(new object()) with { Availability = "offline", Status = "offline",
            Freshness = "stale", LastObservationAt = Now.AddDays(-1), SuccessfulStaleRead = true };
        var stale = AttentionRules.Evaluate("resident", entry, new(), Now).Single(x => x.Rule == "source");
        var offline = AttentionRules.Evaluate("resident", entry with { SuccessfulStaleRead = false }, new(), Now)
            .Single(x => x.Rule == "source");
        Assert.Equal(("bad", "stale"), (stale.Signal, stale.Coverage));
        Assert.Equal(("bad", "unavailable"), (offline.Signal, offline.Coverage));
    }

    [Fact]
    public void FailedTemperatureAndStaleBatteryUseIndependentAcquisitionEvidence()
    {
        var failedAt = Now.AddMinutes(-1);
        var temp = new OperationsMeasurement(3, "Room", "Temp", "temperature", "°C", 23, Now.AddDays(-2),
            null, true, [], Now.AddDays(-2), null, "read-failed") { AcquisitionAttemptAt = failedAt };
        var battery = temp with { Kind = "battery", PointId = 5, Value = 1 };
        var home = new HomeOperationsData([temp,battery]);
        Assert.Equal("bad", Select("home", home, "sensor", "3").Signal);
        Assert.Equal(failedAt, Select("home", home, "sensor", "3").Marker);
        Assert.Equal("unknown", Select("home", home, "battery", "5").Signal);
        var unavailable = Current(home) with { Status = "offline", Availability = "offline" };
        var observed = AttentionRules.Evaluate("home", unavailable, new(), Now);
        Assert.DoesNotContain(observed, o => o.Rule == "sensor" && o.Signal == "good");
        Assert.Contains(observed, o => o.Rule == "sensor" && o.Coverage == "unavailable");
    }

    [Theory]
    [InlineData(false, "running", "none", "notRunning", "bad")]
    [InlineData(false, "stopped", "none", "notRunning", "good")]
    [InlineData(false, "unknown", "none", "notRunning", "unknown")]
    [InlineData(true, "running", "managed", "notApplicable", "good")]
    [InlineData(true, "running", "managed", "unknown", "unknown")]
    [InlineData(true, "running", "managed", "unready", "bad")]
    [InlineData(true, "running", "unmanaged", "unknown", "bad")]
    public void ServiceUsesVerifiedExpectationAndReadiness(bool running, string expected, string management,
        string readiness, string signal)
    {
        var row = new BqServiceStatus("svc", expected, "configured", running, management, readiness, null,
            null, null, null, 0, null);
        Assert.Equal(signal, Select("services", new BqServicesData([row], [], "ok", "ok"), "service", "svc").Signal);
    }

    [Theory]
    [InlineData("transport", "transport", "bad", 4)]
    [InlineData("online", "online", "good", 2)]
    [InlineData("dns", "dns", "unknown", 4)]
    [InlineData("online", "dns", "unknown", 4)]
    public void InternetUsesRawChecksEvenWhenProducerBaselineDisagrees(string a, string b, string signal, int samples)
    {
        var data = new InternetData("online", null, [new("a", a), new("b", b)], Now, false);
        var observation = Select("internet", data, "internet", "connectivity",
            new InternetOperationsOptions { UnhealthySamples = 4, RecoverySamples = 2 });
        Assert.Equal(signal, observation.Signal);
        Assert.Equal(samples, observation.Samples);
    }

    [Fact]
    public void WindowsPreservesIndependentThresholdsAndSamplingGap()
    {
        var data = new WindowsData(95, 88, 100, 1000, [new("C:", 2, 100)], [], [], null, [], null, null,
            null, [], [], false, [], 1);
        var cpu = Select("windows", data, "cpu", "cpu");
        Assert.Equal(("bad", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(45)), (cpu.Signal, cpu.Duration, cpu.MaxGap));
        var ram = Select("windows", data, "memory", "memory");
        Assert.Equal(("hold", TimeSpan.FromMinutes(3)), (ram.Signal, ram.Duration));
        Assert.Equal("error", Select("windows", data, "disk", "C:").Severity);
    }

    [Fact]
    public void StoppedRuntimeSuppressesDependentNewSignals()
    {
        var i = new ResidentInstance("keeper", "Keeper", true, false, "degraded", "idle", Now, null, null,
            null, null, null, 4, null, null, null, []);
        var connector = new ResidentConnector("realm", "keeper", "failed", "poll", Now, true);
        var data = new ResidentData("stopped", Now, 1, 1, 0, [i], [connector]);
        Assert.Equal("bad", Select("resident", data, "runtime", "runtime").Signal);
        foreach (var rule in new[] { "residentHealth", "residentWakes", "residentConnector" })
            Assert.Equal("na", Select("resident", data, rule, rule == "residentConnector" ? "keeper/realm" : "keeper").Signal);
        Assert.Equal("unknown", Select("resident", data with { RuntimeStatus = "unknown" }, "runtime", "runtime").Signal);
        Assert.Equal("bad", Select("resident", data with { RuntimeStatus = "ready" }, "residentHealth", "keeper").Signal);
    }

    [Fact]
    public void WarningRecoveryRequiresCompleteFreshGeographicEnumeration()
    {
        var w = new SmhiWarning("a", "RED", "Röd", "Snö", "Stockholm", Now.AddHours(-1), Now.AddHours(-1), null);
        var list = new SmhiWarningsData([w], false, Now.AddSeconds(-10));
        var positive = Select("smhiWarnings", list, "smhi", "a");
        Assert.Equal(("bad", "error", w.PublishedAt), (positive.Signal, positive.Severity, positive.SourceTime));
        Assert.Equal("unknown", Select("smhiWarnings", list, "smhi", "*").Signal);
        Assert.Equal("good", Select("smhiWarnings", list with { Warnings = [], GeographicCoverageComplete = true }, "smhi", "*").Signal);
    }

    [Fact]
    public void CanonicalRepositorySeparatesEqualDisplayNamesInRecurringErrors()
    {
        var history = new AgentHistoryData([], [], new(null,null,null,null), new(null,null,null,null), [], [],
            0, Now.AddDays(-9), true, true)
        {
            RecurrenceEvidence = [new("team/foo", "implement", true, "error", Now), new("other/foo", "implement", true, "success", Now)]
        };
        Assert.Equal("bad", Select("agentHistory", history, "agentRecurring", "team/foo/implement").Signal);
        Assert.Equal("good", Select("agentHistory", history, "agentRecurring", "other/foo/implement").Signal);
    }

    [Fact]
    public void QuietLogWithVerifiedScanIsAvailableAndUsesScanForWindowMembership()
    {
        var data = new AgentHistoryData([], [], new(null,null,null,null), new(null,null,null,null), [], [],
            0, Now.AddDays(-9), true, true)
        {
            RecurrenceEvidence = [new("team/repo", "implement", true, "error", Now.AddHours(-25))],
            ScannedAt = Now
        };
        var entry = Current(data) with { LastObservationAt = Now.AddHours(-25), Status = "stale" };
        var result = AttentionRules.Evaluate("agentHistory", entry, new(), Now);
        Assert.Contains(result, x => x.Rule == "source" && x.Signal == "good");
        Assert.Contains(result, x => x.Rule == "agentRecurring" && x.Entity == "team/repo/implement" &&
            x.Signal == "good" && x.Marker == Now);
        var cached = AttentionRules.Evaluate("agentHistory", entry, new(), Now.AddSeconds(25));
        Assert.Equal(result, cached);
    }

    [Fact]
    public void CapacityFallbackRetainsCapturedTimeAndDistinguishesMissingPermission()
    {
        var data = new CodexCapacityData("jsonl", [new("week", "Vecka", 90, 10, null, null, null)], [], null, null, null);
        var entry = Current(data) with { LastObservationAt = Now.AddMinutes(-1) };
        var rows = AttentionRules.Evaluate("codexCapacity", entry, new(), Now);
        var quota = rows.Single(o => o.Entity == "week");
        Assert.Equal(entry.LastObservationAt, quota.Marker);
        Assert.Equal("bad", quota.Signal);
        Assert.Contains(rows, r => r.Rule == "quotaBlocked" && r.Signal == "unknown");
        Assert.Contains(rows, r => r.Rule == "quotaFallback" && r.Signal == "bad");
    }

    [Fact]
    public void CostGraceAndMissingCoverageUseRetrievalSeparatelyFromBucketTime()
    {
        var cost = new OpenAiUsageData([], [], [], [], [], [], [], [], false, "UTC", Now.AddHours(-50),
            new(false,false,false,false), []);
        var entry = Current(cost) with { Status = "stale", LastObservationAt = cost.CostReportedThrough };
        var rows = AttentionRules.Evaluate("openAiUsage", entry, new OpenAiUsageOptions(), Now);
        Assert.Contains(rows, r => r.Rule == "source" && r.Signal == "good");
        Assert.Contains(rows, r => r.Rule == "costCoverage" && r.Entity == "coverage" && r.Signal == "bad" && r.Marker == Now);
        Assert.Contains(rows, r => r.Rule == "costThreshold" && r.Signal == "na");
        Assert.Contains(rows, r => r.Rule == "openai.low-credit" && r.Signal == "unknown");
    }

    [Fact]
    public void OddmintPrefersFreshBusinessAndUsesFallbacksOwnStamp()
    {
        var b = new OddmintBusinessData(1, true, null, null, null, null, null, null, null, [], []);
        var hq = Current(new OddmintData("day", "live", null, false, null, null, [])) with { LastObservationAt = Now.AddSeconds(-10) };
        var first = AttentionRules.OddmintMode(Current(b), hq, new(), new(), Now).Single();
        var fallback = AttentionRules.OddmintMode(Current(b) with { Availability = "offline" }, hq, new(), new(), Now).Single();
        Assert.Equal((first.Id, "good", Now.AddSeconds(-10)), (fallback.Id, fallback.Signal, fallback.Marker));
        Assert.Equal("bad", first.Signal);
    }
}
