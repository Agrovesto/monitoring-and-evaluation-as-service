using Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.HealthChecks;

/// <summary>Response shaping shared by all probe surfaces.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class HealthCheckResponseTests
{
    // The overall report status and an individual entry's status are independent:
    // one degraded check drags the report down, a healthy one does not.
    private static HealthReport Report(HealthStatus status, HealthStatus? entryStatus = null) => new(
        new Dictionary<string, HealthReportEntry>
        {
            // data (dictionary) comes before tags (string collection)
            ["sql-server"] = new(entryStatus ?? status, "checked", TimeSpan.FromMilliseconds(3),
                null, new Dictionary<string, object> { ["server"] = "db-1" }, ["database"])
        },
        TimeSpan.FromMilliseconds(4));

    [Theory]
    [InlineData(HealthStatus.Healthy, 200)]
    [InlineData(HealthStatus.Degraded, 200)]
    [InlineData(HealthStatus.Unhealthy, 503)]
    public void StatusCodeFor_MapsHealthStatus(HealthStatus status, int expected)
    {
        Assert.Equal(expected, HealthCheckEndpoint.StatusCodeFor(status));
    }

    [Fact]
    public void Build_IncludesServiceIdentityUptimeAndChecks()
    {
        var payload = HealthCheckEndpoint.Build(Report(HealthStatus.Healthy),
            "monitoring-evaluation", "1.0.0");
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        Assert.Contains("monitoring-evaluation", json);
        Assert.Contains("uptimeSeconds", json);
        Assert.Contains("totalDurationMs", json);
        Assert.Contains("ready", json);
        Assert.Contains("sql-server", json);
        Assert.DoesNotContain("db-1", json);
        Assert.DoesNotContain("data", json);
        Assert.DoesNotContain("tags", json);
    }

    [Fact]
    public void BuildSummary_OmitsChecksWhenNotRequested()
    {
        // BuildSummary returns object; the tests need the concrete dictionary.
        var summary = Assert.IsType<Dictionary<string, object?>>(
            HealthCheckEndpoint.BuildSummary(Report(HealthStatus.Healthy),
                "monitoring-evaluation", "1.0.0", includeChecks: false));

        Assert.Equal("Healthy", summary["status"]);
        Assert.False(summary.ContainsKey("checks"));
    }

    [Fact]
    public void BuildSummary_IncludesChecksWhenRequested()
    {
        var summary = Assert.IsType<Dictionary<string, object?>>(
            HealthCheckEndpoint.BuildSummary(Report(HealthStatus.Degraded, HealthStatus.Healthy),
                "monitoring-evaluation", "1.0.0", includeChecks: true));

        var checks = Assert.IsType<HealthCheckEndpoint.HealthCheckSummaryEntry[]>(summary["checks"]);
        var check = Assert.Single(checks);
        Assert.Equal("sql-server", check.Name);
        Assert.Equal("Healthy", check.Status);
        Assert.True(check.DurationMs >= 0);
    }
}
