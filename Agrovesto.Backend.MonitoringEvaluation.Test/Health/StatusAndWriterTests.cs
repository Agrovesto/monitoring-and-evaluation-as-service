using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.API.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Health;

public sealed class StatusReportBuilderTests
{
    private static PlatformServiceInfo Service { get; } = new(
        "monitoring-evaluation-api", "nomaos", "1.0.0", "deadbeef", "staging", "inst-7", "green",
        DateTimeOffset.UtcNow.AddSeconds(-30));

    private static HealthReport Report(params (string Name, HealthStatus Status, string[] Tags)[] checks)
    {
        var entries = checks.ToDictionary(
            c => c.Name,
            c => new HealthReportEntry(
                c.Status,
                description: $"{c.Name} detail with Password=S3NTINEL-fake-check-password",
                duration: TimeSpan.FromMilliseconds(3),
                exception: null,
                data: null,
                tags: c.Tags));
        return new HealthReport(entries, TimeSpan.FromMilliseconds(9));
    }

    [Fact]
    public void Ready_flag_comes_from_ready_tagged_checks_only()
    {
        var report = Report(
            ("self", HealthStatus.Healthy, ["live"]),
            ("sql-server", HealthStatus.Healthy, ["ready"]),
            ("optional-info", HealthStatus.Degraded, ["diagnostics"])); // must not flip readiness

        var model = StatusReportBuilder.Build(report, Service);

        Assert.True(model.Ready.Ok);
        Assert.True(model.Live.Ok);
        Assert.Equal("Degraded", model.Status);
        Assert.Equal(1, model.Ready.CheckCount);
        Assert.Equal(1, model.Live.CheckCount);
        Assert.Equal(3, model.Checks.Count);
    }

    [Fact]
    public void Unhealthy_ready_check_drives_not_ready()
    {
        var report = Report(
            ("self", HealthStatus.Healthy, ["live"]),
            ("sql-server", HealthStatus.Unhealthy, ["ready"]));

        var model = StatusReportBuilder.Build(report, Service);

        Assert.False(model.Ready.Ok);
        Assert.False(model.Ready.Degraded);
        Assert.True(model.Live.Ok); // liveness independent of dependency failure
    }

    [Fact]
    public void All_flags_report_and_identity_is_carried()
    {
        var report = Report(("self", HealthStatus.Healthy, ["live"]));
        var model = StatusReportBuilder.Build(report, Service);

        Assert.Equal("monitoring-evaluation-api", model.Service);
        Assert.Equal("nomaos", model.ServiceNamespace);
        Assert.Equal("1.0.0", model.Version);
        Assert.Equal("deadbeef", model.Commit);
        Assert.Equal("staging", model.Environment);
        Assert.Equal("green", model.Slot);
        Assert.True(model.UptimeSeconds >= 29);
        Assert.True(model.Process.WorkingSetBytes > 0);
        Assert.True(model.Process.ThreadCount > 0);
        Assert.True(model.Runtime.ClrVersion.Length > 0);
    }

    [Fact]
    public void Check_descriptions_are_sanitized()
    {
        var report = Report(("sql-server", HealthStatus.Unhealthy, ["ready"]));
        var model = StatusReportBuilder.Build(report, Service);

        var check = Assert.Single(model.Checks);
        Assert.DoesNotContain("S3NTINEL-fake-check-password", check.Description);
        Assert.Contains("***REDACTED***", check.Description);
    }
}

public sealed class HealthResponseWriterTests
{
    private static PlatformServiceInfo Service { get; } = new(
        "monitoring-evaluation-api", "nomaos", "2.0.0", "cafe01", "test", "inst", "blue", DateTimeOffset.UtcNow);

    private static HealthReport Report()
    {
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["sql-server"] = new(HealthStatus.Unhealthy, "boom Password=S3NTINEL9",
                TimeSpan.FromMilliseconds(4), null, null, ["ready", "database"]),
            ["self"] = new(HealthStatus.Healthy, "ok", TimeSpan.FromMilliseconds(1), null, null, ["live"])
        };
        return new HealthReport(entries, TimeSpan.FromMilliseconds(5));
    }

    [Fact]
    public void Gating_status_codes_match_contract()
    {
        Assert.Equal(200, HealthResponseWriter.GatingStatusCodes[HealthStatus.Healthy]);
        Assert.Equal(200, HealthResponseWriter.GatingStatusCodes[HealthStatus.Degraded]);
        Assert.Equal(503, HealthResponseWriter.GatingStatusCodes[HealthStatus.Unhealthy]);
    }

    [Fact]
    public async Task Detailed_body_contains_identity_and_sanitized_checks()
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        await HealthResponseWriter.WriteDetailedAsync(http, Report(), Service);

        Assert.Equal("application/json", http.Response.ContentType);
        Assert.Equal("no-store, no-cache, must-revalidate", http.Response.Headers.CacheControl.ToString());

        http.Response.Body.Position = 0;
        var json = await System.Text.Json.JsonDocument.ParseAsync(http.Response.Body);
        var root = json.RootElement;
        Assert.Equal("Unhealthy", root.GetProperty("status").GetString());
        Assert.Equal("2.0.0", root.GetProperty("version").GetString());
        Assert.Equal("cafe01", root.GetProperty("commit").GetString());

        var firstCheck = root.GetProperty("checks")[0];
        Assert.DoesNotContain("S3NTINEL9", root.ToString());
        Assert.True(root.GetProperty("checks").GetArrayLength() == 2);
        Assert.True(firstCheck.GetProperty("durationMs").GetDouble() >= 0);
    }

    [Fact]
    public async Task Minimal_body_hides_dependency_detail()
    {
        var http = new DefaultHttpContext();
        http.Response.Body = new MemoryStream();

        await HealthResponseWriter.WriteMinimalAsync(http, Report());

        http.Response.Body.Position = 0;
        var json = await System.Text.Json.JsonDocument.ParseAsync(http.Response.Body);
        Assert.Equal("Unhealthy", json.RootElement.GetProperty("status").GetString());
        Assert.False(json.RootElement.TryGetProperty("checks", out _));
    }

    [Fact]
    public void Sanitize_handles_null_and_secret_text()
    {
        Assert.Null(HealthResponseWriter.Sanitize(null));
        Assert.Equal("ok", HealthResponseWriter.Sanitize("ok"));
        Assert.Contains("***", HealthResponseWriter.Sanitize("Error: password=S3NTINEL!"));
    }
}
