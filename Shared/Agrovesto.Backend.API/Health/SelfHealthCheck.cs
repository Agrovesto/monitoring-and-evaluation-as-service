using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Liveness ("self") check: proves the process itself is responsive —
/// it performs no database, cache, secret-store or third-party calls.
/// Reported as the single <c>live</c>-tagged check so /health/live always
/// has a non-empty, meaningful result.
/// </summary>
public sealed class SelfHealthCheck : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>
        {
            ["dependency"] = "self",
            ["clr"] = System.Environment.Version.ToString(),
            ["processId"] = System.Environment.ProcessId
        };
        return Task.FromResult(HealthCheckResult.Healthy("Process is responsive.", data));
    }
}

/// <summary>
/// Validates that mandatory startup configuration is present (values are
/// never reported — only key names). A missing required key in production
/// makes readiness Unhealthy rather than a misleading Degraded.
/// The required keys are supplied by the host at registration time.
/// </summary>
public sealed class RequiredConfigurationHealthCheck : IHealthCheck
{
    private readonly IConfiguration _configuration;
    private readonly IReadOnlyList<string> _requiredKeys;

    public RequiredConfigurationHealthCheck(IConfiguration configuration, IReadOnlyList<string> requiredKeys)
    {
        _configuration = configuration;
        _requiredKeys = requiredKeys;
    }

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var missing = new List<string>();
        foreach (var key in _requiredKeys)
        {
            if (string.IsNullOrWhiteSpace(_configuration[key]))
                missing.Add(key);
        }

        if (missing.Count == 0)
        {
            return Task.FromResult(HealthCheckResult.Healthy(
                "Required configuration is present.",
                new Dictionary<string, object> { ["checkedKeys"] = _requiredKeys.Count }));
        }

        return Task.FromResult(HealthCheckResult.Unhealthy(
            $"Required configuration is missing: {string.Join(", ", missing)} (names only — values are never reported).",
            data: new Dictionary<string, object> { ["missingKeys"] = missing }));
    }
}
