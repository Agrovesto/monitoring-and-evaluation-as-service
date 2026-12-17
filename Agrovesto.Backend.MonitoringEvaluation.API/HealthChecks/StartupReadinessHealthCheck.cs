using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>
/// Startup probe: healthy only once the host has finished booting (configuration loaded,
/// migrations verified, request pipeline built). Used by orchestrators to wait before
/// routing traffic, and reported separately so a failed boot is visible even when the
/// process is still alive.
/// </summary>
public sealed class StartupReadinessHealthCheck(
    IOptions<ProbeOptions> probeOptions) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var state = Observability.StartupTracker.Current;
        var data = new Dictionary<string, object>
        {
            ["state"] = state.ToString(),
            ["started_at"] = Observability.StartupTracker.StartedAt.ToString("O"),
            ["duration_ms"] = Observability.StartupTracker.StartupDuration.TotalMilliseconds,
            ["phases"] = Observability.StartupTracker.RecordedPhases
                .Select(phase => Math.Round(phase.TotalMilliseconds, 1)).ToArray()
        };

        if (state == Observability.StartupTracker.State.Failed)
        {
            data["error_present"] = Observability.StartupTracker.LastError is not null;
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "Startup failed; inspect application logs.", data: data));
        }

        if (state != Observability.StartupTracker.State.Ready)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Startup is not complete.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy("Startup complete.", data));
    }
}
