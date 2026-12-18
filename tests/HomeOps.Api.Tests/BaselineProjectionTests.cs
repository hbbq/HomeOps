using System.Text.Json;
using HomeOps.Api.History.Baselines;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class BaselineProjectionTests
{
    private static readonly DateTimeOffset End = new(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MatchedMedianIsIndependentOfTrendAndRevisionIsPrivate()
    {
        var input = Sample([4.7, 7.3, 4.7, -3.4, -5.9, -3.8, -1.1]) with
        {
            Observed = 2.5, Trend = new("PT3H", -.2), Revision = "private-revision"
        };
        var (item, manifest) = BaselineProjection.Project(input, End);
        Assert.Equal(-1.1, item.Baseline.Median);
        Assert.Equal(-3.6, item.Baseline.Q1);
        Assert.Equal(4.7, item.Baseline.Q3);
        Assert.Equal(3.6, item.Delta);
        Assert.Equal(-.2, item.Trend!.Delta);
        Assert.Null(item.RelativeDelta);
        Assert.Null(item.Percentile);
        Assert.DoesNotContain("private-revision", JsonSerializer.Serialize(item));
        Assert.Equal("private-revision", manifest.Input.Revision);
        Assert.Equal(item.Evidence, BaselineProjection.Project(input, End).Item.Evidence);
        Assert.NotEqual(item.Evidence, BaselineProjection.Project(input with { Revision = "corrected" }, End).Item.Evidence);
        var stale = BaselineProjection.Project(input with { Status = "stale" }, End).Item;
        Assert.Null(stale.Baseline.Median);
        Assert.Null(stale.Observation);
    }

    [Fact]
    public void EqualBlocksOutweighHourDensityAndNoHourlyPseudoReplication()
    {
        var blocks = Sample([1, 1, 1, 1, 9, 9, 9]).Reference.Blocks.Select(b =>
            b with { Values = Enumerable.Repeat(b.Value!.Value, b.Value == 1 ? 18 : 24).ToArray() }).ToArray();
        var result = Stats.Describe(blocks, "allHours7d", 3, false);
        Assert.Equal(1, result.Median);
        Assert.Equal(9, result.Q3);
        Assert.Null(result.Percentile);
    }

    [Fact]
    public void MidrankHandlesTiesAndOutliersWithoutRatiosForSparseOrFlatData()
    {
        var values = Enumerable.Range(0, 21).Select(i => i == 20 ? 1e9 : i / 2d).ToArray();
        var result = Stats.Describe(Sample(values).Reference.Blocks, "daily12w", 5, true);
        Assert.Equal(5, result.Median);
        Assert.Equal(50, result.Percentile);
        var sparse = Sample([.. new double[20], 1000]);
        var item = BaselineProjection.Project(sparse with
        {
            Metric = "git.commits", Window = "4h", Start = End.AddHours(-4), Observed = 0,
            Reference = sparse.Reference with { Type = "daily12w" }
        }, End).Item;
        Assert.Equal(0d, item.Baseline.Median);
        Assert.Equal(0d, item.Baseline.Mad);
        Assert.Null(item.Percentile);
        Assert.Null(item.RelativeDelta);
        Assert.Equal(.047619, item.Baseline.ActiveFraction);
    }

    [Theory]
    [InlineData(10, .5)]
    [InlineData(1, null)]
    public void RatiosRequireAStableDigitalDenominator(int scale, double? expected)
    {
        var sample = Sample([scale, 2 * scale, 3 * scale]);
        var input = sample with
        {
            Metric = "codex.sessions", Unit = "sessions", Window = "4h", Start = End.AddHours(-4),
            Observed = 3 * scale, Reference = sample.Reference with { Type = "daily12w" }
        };
        Assert.Equal(expected, BaselineProjection.Project(input, End).Item.RelativeDelta);
    }

    [Theory]
    [InlineData("?asOf=2026-12-18T13:00:00Z&source=weather", true)]
    [InlineData("?asOf=2026-12-18T14:00:00%2B01:00", true)]
    [InlineData("?asOf=2026-12-18T14:00:00Z", false)]
    [InlineData("?asOf=2026-12-18T12:00:00", false)]
    [InlineData("?source=git&source=codex", false)]
    [InlineData("?source=unknown", false)]
    [InlineData("?extra=yes", false)]
    public void StrictReplaySelection(string query, bool expected)
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new(query);
        Assert.Equal(expected, BaselineEndpoints.TryQuery(http.Request.Query, End, out var asOf, out _));
        if (expected) Assert.Equal(End, asOf);
    }

    private static Input Sample(double[] values) => new("outdoor.temperature", "°C", "instant", null,
        End, 1, "available", new("localTime7d", values.Select((v, i) =>
            new Block(End.AddDays(-i - 1).AddHours(-1), End.AddDays(-i - 1).AddHours(1), v, 1, 3, 3))
            .ToArray(), values.Length, "moderate", []));
}
