using System.Net;
using Agrovesto.Backend.MonitoringEvaluation.Test.Support;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

/// <summary>
/// Proves the two rate-limit edges of the contract: operational probes are
/// never throttled (infra consumers stay reachable), while the business
/// surface gets HTTP 429 past the configured budget.
/// </summary>
public sealed class RateLimitingIntegrationTests
{
    [Fact]
    public async Task Probes_bypass_but_business_endpoints_are_limited()
    {
        using var factory = new MeApiFactory("Development", new Dictionary<string, string?>
        {
            ["RateLimiting:Enabled"] = "true",
            ["RateLimiting:PermitLimit"] = "2",
            ["RateLimiting:WindowSeconds"] = "60"
        });
        var client = factory.CreateClient();

        for (var i = 0; i < 20; i++)
        {
            var probe = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        }
        var status = await client.GetAsync("/status");
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);

        // Business surface: two allowed within the window, third rejected.
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
            statuses.Add((await client.GetAsync("/")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[2]);
    }
}
