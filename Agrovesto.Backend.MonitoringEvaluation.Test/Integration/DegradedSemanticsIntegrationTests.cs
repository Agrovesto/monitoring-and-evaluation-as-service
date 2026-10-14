using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.API.Observability;
using Agrovesto.Backend.MonitoringEvaluation.Test.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

/// <summary>
/// Verifies the live/ready/summary/status gating semantics of the REAL
/// endpoint mapping (MapPlatformHealthEndpoints) against synthetic check
/// states — including that a Degraded optional dependency must not block
/// readiness, and that empty-check readiness is impossible.
/// </summary>
public sealed class DegradedSemanticsIntegrationTests
{
    private static WebApplication BuildHost(
        HealthStatus optionalStatus = HealthStatus.Degraded,
        HealthStatus requiredStatus = HealthStatus.Healthy)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();

        var service = new PlatformServiceInfo(
            "monitoring-evaluation-api", "nomaos", "1.0.0", "sha1", "test", "inst", "blue", DateTimeOffset.UtcNow);
        builder.Services.AddSingleton(service);
        builder.Services.Configure<InternalAccessOptions>(o => o.Enabled = false);
        builder.Services.AddSingleton<InternalEndpointGuard>();
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck("sql-server", () => requiredStatus == HealthStatus.Healthy
                    ? HealthCheckResult.Healthy()
                    : new HealthCheckResult(requiredStatus, "required down"),
                failureStatus: HealthStatus.Unhealthy,
                tags: ["ready"])
            .AddCheck("external-optional", () => optionalStatus == HealthStatus.Healthy
                    ? HealthCheckResult.Healthy()
                    : HealthCheckResult.Degraded("optional dependency flapping"),
                failureStatus: HealthStatus.Degraded,
                tags: ["diagnostics"]);

        var app = builder.Build();
        app.MapPlatformHealthEndpoints();
        return app;
    }

    [Fact]
    public async Task Degraded_optional_dependency_never_blocks()
    {
        await using var app = BuildHost(optionalStatus: HealthStatus.Degraded, requiredStatus: HealthStatus.Healthy);
        await app.StartAsync();
        var client = app.GetTestClient();

        var summary = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
        var summaryJson = await summary.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Degraded", summaryJson.GetProperty("status").GetString());

        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var readyJson = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Healthy", readyJson.GetProperty("status").GetString());
        Assert.DoesNotContain(
            readyJson.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()),
            name => name == "external-optional");

        var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Fact]
    public async Task Required_dependency_failure_blocks_ready_but_not_live()
    {
        await using var app = BuildHost(requiredStatus: HealthStatus.Unhealthy);
        await app.StartAsync();
        var client = app.GetTestClient();

        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var readyJson = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(readyJson.GetProperty("checks").GetArrayLength() >= 1); // not an empty pass

        var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        var status = await client.GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode); // not a gate
        var statusJson = await status.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(statusJson.GetProperty("ready").GetProperty("ok").GetBoolean());
        Assert.True(statusJson.GetProperty("live").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Readiness_body_reflects_each_ready_check()
    {
        await using var app = BuildHost();
        await app.StartAsync();
        var client = app.GetTestClient();

        var ready = await client.GetAsync("/health/ready");
        var json = await ready.Content.ReadFromJsonAsync<JsonElement>();

        var names = json.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray();
        Assert.Equal(["sql-server"], names); // only ready-tagged checks appear
    }
}
