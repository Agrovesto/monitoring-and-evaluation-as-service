using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Text.Json.Serialization;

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

    public static object BuildUptime(string serviceName, string serviceVersion)
    {
        var uptime = DateTimeOffset.UtcNow - StartupTracker.StartedAt;
        return new
        {
            status = "Healthy",
            ready = StartupTracker.ReadyAt is not null,
            service = serviceName,
            version = serviceVersion,
            environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Unknown",
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            uptimeSeconds = Math.Round(uptime.TotalSeconds, 2)
        };
    }

    public static object Build(HealthReport report, string serviceName, string serviceVersion)
    {
        var uptime = DateTimeOffset.UtcNow - StartupTracker.StartedAt;

        return new
        {
            status = report.Status.ToString(),
            ready = report.Status != HealthStatus.Unhealthy,
            service = serviceName,
            version = serviceVersion,
            environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Unknown",
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            uptimeSeconds = Math.Round(uptime.TotalSeconds, 2),
            startup = new
            {
                state = StartupTracker.Current.ToString(),
                started_at = StartupTracker.StartedAt.ToString("O"),
                readyAt = StartupTracker.ReadyAt?.ToString("O"),
                durationMs = Math.Round(StartupTracker.StartupDuration.TotalMilliseconds, 1),
                lastError = StartupTracker.LastError is null ? null : "Startup failed; inspect protected logs."
            },
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString(),
                description = entry.Value.Status == HealthStatus.Healthy ? "Check passed" : "Check requires attention",
                durationMs = Math.Round(entry.Value.Duration.TotalMilliseconds, 1)
            })
        };
    }

    internal static object BuildSummary(HealthReport report, string serviceName, string serviceVersion,
        bool includeChecks = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["status"] = report.Status.ToString(),
            ["ready"] = report.Status != HealthStatus.Unhealthy,
            ["service"] = serviceName,
            ["version"] = serviceVersion,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O"),
            ["totalDurationMs"] = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            ["uptimeSeconds"] = Math.Round((DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds, 2)
        };

        if (includeChecks)
        {
            // A named type, not an anonymous one: this is part of the probe's public
            // JSON contract, and consumers (and tests) need to name it.
            payload["checks"] = report.Entries.Select(entry => new HealthCheckSummaryEntry(
                entry.Key,
                entry.Value.Status.ToString(),
                entry.Value.Status == HealthStatus.Healthy ? "Check passed" : "Check requires attention",
                Math.Round(entry.Value.Duration.TotalMilliseconds, 1))).ToArray();
        }

        return payload;
    }

    /// <summary>One entry in the <c>checks</c> map of a probe response.</summary>
    public sealed record HealthCheckSummaryEntry(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("durationMs")] double DurationMs);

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


