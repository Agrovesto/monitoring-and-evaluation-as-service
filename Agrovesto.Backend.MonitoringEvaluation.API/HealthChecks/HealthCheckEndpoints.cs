using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>
/// Builds the probe response for <c>/health</c> (and the controller-driven
/// <c>/api/v2/m-and-e/*</c> variants). Kept in one place so every surface reports the
/// same shape.
/// </summary>
public static class HealthCheckEndpoint
{
    public static async Task WriteResponseAsync(HttpContext context, HealthReport report,
        string serviceName, string serviceVersion)
    {
        var payload = Build(report, serviceName, serviceVersion);

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Service-Name"] = serviceName;
        context.Response.Headers["X-Service-Version"] = serviceVersion;
        context.Response.Headers["Retry-After"] = report.Status == HealthStatus.Unhealthy ? "10" : "0";

        await context.Response.WriteAsJsonAsync(payload, cancellationToken: context.RequestAborted);
    }

    public static object Build(HealthReport report, string serviceName, string serviceVersion)
    {
        var uptime = DateTimeOffset.UtcNow - StartupTracker.StartedAt;

        return new
        {
            status = report.Status.ToString(),
            service = serviceName,
            version = serviceVersion,
            environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Unknown",
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            duration_ms = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            uptime_seconds = Math.Round(uptime.TotalSeconds, 2),
            startup = new
            {
                state = StartupTracker.Current.ToString(),
                started_at = StartupTracker.StartedAt.ToString("O"),
                ready_at = StartupTracker.ReadyAt?.ToString("O"),
                duration_ms = Math.Round(StartupTracker.StartupDuration.TotalMilliseconds, 1),
                last_error = StartupTracker.LastError
            },
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Description,
                duration_ms = Math.Round(entry.Value.Duration.TotalMilliseconds, 1),
                tags = entry.Value.Tags,
                data = entry.Value.Data
            })
        };
    }

    internal static object BuildSummary(HealthReport report, string serviceName, string serviceVersion,
        bool includeChecks = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["status"] = report.Status.ToString(),
            ["service"] = serviceName,
            ["version"] = serviceVersion,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["duration_ms"] = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            ["uptime_seconds"] = Math.Round((DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds, 2)
        };

        if (includeChecks)
        {
            payload["checks"] = report.Entries.ToDictionary(
                entry => entry.Key,
                entry => new
                {
                    status = entry.Value.Status.ToString(),
                    description = entry.Value.Description,
                    duration_ms = Math.Round(entry.Value.Duration.TotalMilliseconds, 1)
                });
        }

        return payload;
    }

    /// <summary>Determines the HTTP status code for a health status.</summary>
    public static int StatusCodeFor(HealthStatus status)
        => status switch
        {
            HealthStatus.Healthy => StatusCodes.Status200OK,
            HealthStatus.Degraded => StatusCodes.Status200OK,
            HealthStatus.Unhealthy => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status503ServiceUnavailable
        };

    public static Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions Map(
        string serviceName, string serviceVersion) => new()
    {
        Predicate = _ => true,
        ResultStatusCodes =
        {
            [HealthStatus.Healthy] = StatusCodes.Status200OK,
            [HealthStatus.Degraded] = StatusCodes.Status200OK,
            [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
        },
        ResponseWriter = (context, report) => WriteResponseAsync(context, report, serviceName, serviceVersion)
    };

    public static Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions MapFilter(
        Func<HealthCheckRegistration, bool> predicate, string serviceName, string serviceVersion) => new()
    {
        Predicate = predicate,
        ResultStatusCodes =
        {
            [HealthStatus.Healthy] = StatusCodes.Status200OK,
            [HealthStatus.Degraded] = StatusCodes.Status200OK,
            [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
        },
        ResponseWriter = (context, report) => WriteResponseAsync(context, report, serviceName, serviceVersion)
    };
}


