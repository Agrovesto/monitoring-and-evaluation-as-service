using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agrovesto.Backend.MonitoringEvaluation.Test.Support;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

/// <summary>
/// Exercises the health surface of the REAL service startup pipeline
/// (NomaosMicroserviceHost) with only the SQL probe injective-double
/// replaced. This is the wiring proof: checks observed here are exactly
/// what the container serves.
/// </summary>
public sealed class HealthEndpointsIntegrationTests : IClassFixture<MeApiFactory>, IDisposable
{
    private readonly MeApiFactory _factory;
    private readonly HttpClient _client;

    public HealthEndpointsIntegrationTests(MeApiFactory factory)
    {
        _factory = factory;
        _factory.SqlProbe.Succeeds = true;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Liveness_is_self_only_and_minimal()
    {
        var probeCallsBefore = _factory.SqlProbe.CallCount;

        var response = await _client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store, no-cache, must-revalidate", response.Headers.CacheControl?.ToString());
        Assert.False(response.Headers.Location is not null); // probes must not be redirected

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Healthy", json.GetProperty("status").GetString());
        Assert.False(json.TryGetProperty("checks", out _)); // minimal body
        Assert.True(json.TryGetProperty("timestampUtc", out _));

        Assert.Equal(probeCallsBefore, _factory.SqlProbe.CallCount); // no dependency calls
    }

    [Fact]
    public async Task Readiness_healthy_reports_identity_and_nonempty_checks()
    {
        var response = await _client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal("Healthy", json.GetProperty("status").GetString());
        Assert.Equal("monitoring-evaluation-api", json.GetProperty("service").GetString());
        Assert.Equal("9.9.9-test", json.GetProperty("version").GetString());
        Assert.Equal("testcommitsha", json.GetProperty("commit").GetString());

        var checks = json.GetProperty("checks");
        Assert.True(checks.GetArrayLength() >= 2); // sql-server + configuration (never empty)
        var sql = checks.EnumerateArray().Single(c => c.GetProperty("name").GetString() == "sql-server");
        Assert.Equal("Healthy", sql.GetProperty("status").GetString());
        Assert.Contains("ready", sql.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Readiness_sql_failure_is_503_with_nonempty_sanitized_checks_and_live_stays_200()
    {
        _factory.SqlProbe.Succeeds = false;
        _factory.SqlProbe.Error = "Login failed; Password=S3NTINEL-fake-sql-pass;";

        try
        {
            var ready = await _client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);

            var raw = await ready.Content.ReadAsStringAsync();
            Assert.Contains("Unhealthy", raw);
            Assert.Contains("sql-server", raw);
            Assert.DoesNotContain("S3NTINEL-fake-sql-pass", raw); // sanitized

            var live = await _client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode); // liveness independent
        }
        finally
        {
            _factory.SqlProbe.Succeeds = true;
            _factory.SqlProbe.Error = "simulated database outage";
        }
    }

    [Fact]
    public async Task Summary_health_runs_live_and_ready_checks()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var names = json.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToArray();

        Assert.Contains("self", names);
        Assert.Contains("sql-server", names);
        Assert.Contains("configuration", names);
    }

    [Fact]
    public async Task Business_surface_is_preserved()
    {
        var root = await _client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        var rootJson = await root.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("monitoring-evaluation", rootJson.GetProperty("service").GetString());

        // The business controller is mapped. Whatever the data tier does in
        // this test environment, the platform error contract must answer
        // (not a 404 from a lost route or a plain-text crash).
        var business = await _client.GetAsync("/api/v2/m-and-e/dataset-overview");
        var body = await business.Content.ReadAsStringAsync();
        Assert.NotEqual(HttpStatusCode.NotFound, business.StatusCode);
        Assert.Contains("succeeded", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Probes_are_not_redirected_to_https_and_not_cached()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/health/ready");
        request.Headers.Add("X-Forwarded-Proto", "https");
        var response = await _client.SendAsync(request);

        Assert.True(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.ServiceUnavailable);
        Assert.Null(response.Headers.Location);
        Assert.Equal("no-store, no-cache, must-revalidate", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Health_endpoints_are_anonymous_for_infrastructure_consumers()
    {
        var live = await _client.GetAsync("/health/live");
        var ready = await _client.GetAsync("/health/ready");
        var summary = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
    }

    public void Dispose()
    {
        _factory.SqlProbe.Succeeds = true;
        _client.Dispose();
    }
}
