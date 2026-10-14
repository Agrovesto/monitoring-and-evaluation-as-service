using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agrovesto.Backend.MonitoringEvaluation.Test.Support;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

public sealed class StatusAndDemoIntegrationTests
{
    [Fact]
    public async Task Status_requires_internal_access_in_production()
    {
        using var factory = new MeApiFactory("Production");
        var client = factory.CreateClient();

        var anonymous = await client.GetAsync("/status");
        Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);

        var wrongKey = new HttpRequestMessage(HttpMethod.Get, "/status");
        wrongKey.Headers.Add("X-Internal-Api-Key", "not-the-key");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongKey)).StatusCode);

        var rightKey = new HttpRequestMessage(HttpMethod.Get, "/status");
        rightKey.Headers.Add("X-Internal-Api-Key", MeApiFactory.TestInternalApiKey);
        var allowed = await client.SendAsync(rightKey);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        var json = await allowed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("monitoring-evaluation-api", json.GetProperty("service").GetString());
        Assert.Equal("nomaos", json.GetProperty("serviceNamespace").GetString());
        Assert.Equal("9.9.9-test", json.GetProperty("version").GetString());
        Assert.Equal("testcommitsha", json.GetProperty("commit").GetString());
        Assert.Equal("Production", json.GetProperty("environment").GetString());
        Assert.True(json.TryGetProperty("process", out var process) && process.GetProperty("threadCount").GetInt32() > 0);
        Assert.True(json.TryGetProperty("uptimeSeconds", out _));
        Assert.True(json.TryGetProperty("checks", out var checks) && checks.GetArrayLength() >= 1);
        Assert.Equal("no-store, no-cache, must-revalidate", allowed.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Status_stays_200_and_explicit_after_dependency_failure()
    {
        using var factory = new MeApiFactory("Production");
        factory.SqlProbe.Succeeds = false;
        factory.SqlProbe.Error = "auth failed, Password=S3NTINEL-status-pass";
        var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Get, "/status");
        request.Headers.Add("X-Internal-Api-Key", MeApiFactory.TestInternalApiKey);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // not a traffic gate

        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"ok\":false", raw); // ready flag explicitly down
        Assert.Contains("Unhealthy", raw);
        Assert.DoesNotContain("S3NTINEL-status-pass", raw); // sanitized even in operator view
    }

    [Fact]
    public async Task Telemetry_demo_is_guarded_and_returns_trace_identity()
    {
        using var factory = new MeApiFactory("Production");
        var client = factory.CreateClient();

        var anonymous = await client.GetAsync("/internal/telemetry/demo");
        Assert.Equal(HttpStatusCode.Forbidden, anonymous.StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Get, "/internal/telemetry/demo");
        request.Headers.Add("X-Internal-Api-Key", MeApiFactory.TestInternalApiKey);
        var allowed = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        var json = await allowed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("telemetry.demo", json.GetProperty("operation").GetString());
        Assert.Equal("monitoring-evaluation-api", json.GetProperty("service").GetString());
        if (json.GetProperty("sdkListenerPresent").GetBoolean())
        {
            var traceId = json.GetProperty("traceId").GetString();
            var spanId = json.GetProperty("spanId").GetString();
            Assert.Matches("^[0-9a-f]{32}$", traceId);
            Assert.Matches("^[0-9a-f]{16}$", spanId);
        }
    }

    [Fact]
    public async Task Status_is_available_in_development_without_key()
    {
        using var factory = new MeApiFactory("Development");
        var client = factory.CreateClient();

        var response = await client.GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void Missing_required_configuration_fails_startup_with_names_only()
    {
        using var factory = new MeApiFactory("Production", new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = null,
            ["Jwt:Issuer"] = null
        });

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var text = exception.ToString();
        Assert.Contains("ConnectionStrings:DefaultConnection", text);
        Assert.Contains("Jwt:Issuer", text);
        Assert.DoesNotContain("Password", text);
    }

    [Fact]
    public async Task Swagger_is_off_the_public_production_surface_by_default()
    {
        using var factory = new MeApiFactory("Production");
        var client = factory.CreateClient();

        var response = await client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
