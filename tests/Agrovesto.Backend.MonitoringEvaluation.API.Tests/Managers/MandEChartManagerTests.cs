using Agrovesto.Backend.Core.Models.Common.MandEService;
using Agrovesto.Backend.Infrastructure.Entities.Businesses.MandE;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Managers;

/// <summary>Chart definitions and the aggregation used to feed them.</summary>
public sealed class MandEChartManagerTests
{
    private static MandERecord Record(string json) => new()
    {
        MandEDatasetId = 1,
        DataJson = json
    };

    [Fact]
    public async Task CreateChartAsync_PersistsDefinition()
    {
        var harness = new MandEManagerHarness();
        harness.Repository.SeedDataset(MandEManagerHarness.Dataset());

        var id = await harness.Manager.CreateChartAsync(1, new CreateMandEChartDto
        {
            ChartType = "bar",
            XKey = "region",
            YKey = "total",
            GroupByKey = "crop"
        }, MandEManagerHarness.Query());

        var chart = Assert.Single(harness.Repository.Charts);
        Assert.Equal(id, chart.Id);
        Assert.Equal("bar", chart.ChartType);
        Assert.Equal("region", chart.XKey);
        Assert.Equal("total", chart.YKey);
        Assert.Equal("crop", chart.GroupByKey);
    }

    [Fact]
    public async Task AggregateAsync_GroupsByKeyAndSumsValues()
    {
        var harness = new MandEManagerHarness();
        var chart = new MandEChartDefinition { ChartType = "bar", XKey = "region", YKey = "total", GroupByKey = "region" };
        var records = new[]
        {
            Record("""{"region":"North","total":10}"""),
            Record("""{"region":"North","total":5}"""),
            Record("""{"region":"South","total":7}""")
        };

        var points = (await harness.Manager.AggregateAsync(chart, records)).ToList();

        Assert.Equal(2, points.Count);
        Assert.Equal(15m, points.Single(point => point.X == "North").Y);
        Assert.Equal(7m, points.Single(point => point.X == "South").Y);
    }

    [Fact]
    public async Task AggregateAsync_WithoutGroupByReturnsSingleSeries()
    {
        var harness = new MandEManagerHarness();
        var chart = new MandEChartDefinition { ChartType = "line", XKey = "date", YKey = "total" };
        var records = new[]
        {
            Record("""{"date":"2026-01-01","total":3}"""),
            Record("""{"date":"2026-01-02","total":4}""")
        };

        var points = (await harness.Manager.AggregateAsync(chart, records)).ToList();

        // No GroupByKey -> one point with the grand total.
        var point = Assert.Single(points);
        Assert.Equal(7m, point.Y);
    }

    [Fact]
    public async Task AggregateAsync_ThrowsWhenValueIsNotNumeric()
    {
        var harness = new MandEManagerHarness();
        var chart = new MandEChartDefinition { ChartType = "bar", XKey = "region", YKey = "total", GroupByKey = "region" };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            harness.Manager.AggregateAsync(chart, [Record("""{"region":"North","total":"lots"}""")]));
    }
}
