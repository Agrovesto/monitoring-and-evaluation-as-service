using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;
using Agrovesto.Backend.MonitoringEvaluation.API.Hosting;
using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Controllers.V2.Public;

/// <summary>
/// Kubernetes-style probes. The same responses are also mapped at the root
/// (<c>/health</c>, <c>/health/live</c>, ...) so both the platform and the orchestrator
/// can use whichever convention they prefer.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v2/m-and-e")]
[Produces("application/json")]
public sealed class MandEHealthController(
    HealthCheckService healthCheckService,
    ILogger<MandEHealthController> logger) : ControllerBase
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Aggregate health: every registered check, including external dependencies.</summary>
    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken cancellationToken)
    {
        var report = await RunAsync(_ => true, cancellationToken);
        return HealthResult(report, includeChecks: true);
    }

    /// <summary>Liveness: the process is alive and responding. Never depends on downstreams.</summary>
    [HttpGet("health/live")]
    [HttpGet("health/liveness")]
    public IActionResult Live()
    {
        return Ok(new
        {
            status = "Healthy",
            service = MonevalHost.ServiceName,
            version = MonevalHost.ServiceVersion,
            git_sha = MonevalHost.GitSha,
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            uptime_seconds = Math.Round((DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds, 2),
            startup_state = StartupTracker.Current.ToString()
        });
    }

    /// <summary>
    /// Readiness: this instance can serve traffic — startup finished, database reachable,
    /// secrets present and the host disk writable.
    /// </summary>
    [HttpGet("health/ready")]
    [HttpGet("health/readiness")]
    public async Task<IActionResult> Ready(CancellationToken cancellationToken)
    {
        if (StartupTracker.Current != StartupTracker.State.Ready)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "Unhealthy",
                reason = "Startup has not completed.",
                startup_state = StartupTracker.Current.ToString(),
                last_error = StartupTracker.LastError is null
                    ? null
                    : "Startup failed; inspect application logs."
            });
        }

        var report = await RunAsync(registration =>
            registration.Tags.Contains(ProbeOptions.DatabaseTag)
            || registration.Tags.Contains(ProbeOptions.SecretsTag)
            || registration.Tags.Contains(ProbeOptions.CriticalTag)
            || registration.Tags.Contains(ProbeOptions.HostTag), cancellationToken);

        return HealthResult(report, includeChecks: true);
    }

    /// <summary>Startup probe: distinguishes "still booting" (503) from "boot failed" (500).</summary>
    [HttpGet("health/startup")]
    public IActionResult Startup()
    {
        var state = StartupTracker.Current;
        var payload = new
        {
            status = state switch
            {
                StartupTracker.State.Ready => "Healthy",
                StartupTracker.State.Failed => "Unhealthy",
                _ => "Degraded"
            },
            state = state.ToString(),
            started_at = StartupTracker.StartedAt.ToString("O"),
            ready_at = StartupTracker.ReadyAt?.ToString("O"),
            duration_ms = Math.Round(StartupTracker.StartupDuration.TotalMilliseconds, 1),
            phases = StartupTracker.RecordedPhases.Select(phase => new
            {
                duration_ms = Math.Round(phase.TotalMilliseconds, 1)
            }),
            last_error = StartupTracker.LastError is null
                ? null
                : "Startup failed; inspect application logs."
        };

        return state == StartupTracker.State.Ready
            ? Ok(payload)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, payload);
    }

    /// <summary>Uptime, version and build metadata — cheap, no I/O.</summary>
    [HttpGet("status")]
    [HttpGet("uptime")]
    public IActionResult Status()
    {
        var uptime = DateTimeOffset.UtcNow - StartupTracker.StartedAt;

        return Ok(new
        {
            service = MonevalHost.ServiceName,
            version = MonevalHost.ServiceVersion,
            git_sha = MonevalHost.GitSha,
            environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Unknown",
            started_at = StartupTracker.StartedAt.ToString("O"),
            ready_at = StartupTracker.ReadyAt?.ToString("O"),
            uptime_seconds = Math.Round(uptime.TotalSeconds, 2),
            uptime_human = FormatDuration(uptime),
            startup_state = StartupTracker.Current.ToString()
        });
    }

    private async Task<HealthReport> RunAsync(
        Func<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckRegistration, bool> predicate,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            return await healthCheckService.CheckHealthAsync(predicate, timeout.Token);
        }
        catch (OperationCanceledException ex)
        {
            logger.LogWarning(ex, "Health check timed out after {Timeout}s", ProbeTimeout.TotalSeconds);
            return new HealthReport(
                new Dictionary<string, HealthReportEntry>
                {
                    // HealthReportEntry(status, description, duration, exception, data, tags):
                    // data comes before tags.
                    ["timeout"] = new(HealthStatus.Unhealthy, "Health checks timed out.", ProbeTimeout, ex,
                        new Dictionary<string, object>(), Array.Empty<string>())
                },
                ProbeTimeout);
        }
    }

    private IActionResult HealthResult(HealthReport report, bool includeChecks)
    {
        var statusCode = HealthCheckEndpoint.StatusCodeFor(report.Status);
        var payload = HealthCheckEndpoint.BuildSummary(report, MonevalHost.ServiceName,
            MonevalHost.ServiceVersion, includeChecks);
        return StatusCode(statusCode, payload);
    }

    private static string FormatDuration(TimeSpan uptime)
    {
        if (uptime.TotalDays >= 1)
        {
            return $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m";
        }

        if (uptime.TotalHours >= 1)
        {
            return $"{uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s";
        }

        return uptime.TotalMinutes >= 1
            ? $"{uptime.Minutes}m {uptime.Seconds}s"
            : $"{uptime.Seconds}s";
    }
}
