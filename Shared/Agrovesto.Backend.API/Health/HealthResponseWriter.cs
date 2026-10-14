using System.Text.Json;
using System.Text.Json.Serialization;
using Agrovesto.Backend.API.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// JSON response contracts for the health surface. All payloads carry UTC
/// timestamps, no-store cache headers and sanitized check detail
/// (connection strings / secrets are scrubbed through the shared redactor).
/// </summary>
public static class HealthResponseWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Status-code mapping shared by /health and /health/ready.</summary>
    public static IReadOnlyDictionary<HealthStatus, int> GatingStatusCodes { get; } =
        new Dictionary<HealthStatus, int>
        {
            [HealthStatus.Healthy] = StatusCodes.Status200OK,
            [HealthStatus.Degraded] = StatusCodes.Status200OK,
            [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
        };

    public static void SetNoStoreHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "0";
    }

    /// <summary>Minimal liveness body: no dependency detail at all.</summary>
    public static Task WriteMinimalAsync(HttpContext context, HealthReport report)
    {
        SetNoStoreHeaders(context);
        context.Response.ContentType = "application/json";
        var payload = new MinimalHealthResponse(
            Status: report.Status.ToString(),
            TimestampUtc: DateTimeOffset.UtcNow);
        return context.Response.WriteAsJsonAsync(payload, SerializerOptions);
    }

    /// <summary>
    /// Detailed readiness/summary body used by /health and /health/ready.
    /// Includes the service identity so deploy verification can assert the
    /// expected build instead of merely "some 200".
    /// </summary>
    public static Task WriteDetailedAsync(
        HttpContext context,
        HealthReport report,
        PlatformServiceInfo service)
    {
        SetNoStoreHeaders(context);
        context.Response.ContentType = "application/json";
        var payload = BuildDetailedPayload(report, service);
        return context.Response.WriteAsJsonAsync(payload, SerializerOptions);
    }

    internal static DetailedHealthResponse BuildDetailedPayload(HealthReport report, PlatformServiceInfo service) =>
        new(
            Status: report.Status.ToString(),
            Service: service.ServiceName,
            Version: service.Version,
            Commit: service.CommitSha,
            Environment: service.Environment,
            Slot: service.Slot,
            TimestampUtc: DateTimeOffset.UtcNow,
            TotalDurationMs: Math.Round(report.TotalDuration.TotalMilliseconds, 2),
            Checks: report.Entries
                .Select(entry => new HealthCheckEntry(
                    Name: entry.Key,
                    Status: entry.Value.Status.ToString(),
                    Description: Sanitize(entry.Value.Description),
                    DurationMs: Math.Round(entry.Value.Duration.TotalMilliseconds, 2),
                    Tags: entry.Value.Tags.OrderBy(t => t, StringComparer.Ordinal).ToArray()))
                .ToArray());

    internal static string? Sanitize(string? description) =>
        string.IsNullOrEmpty(description) ? description : SensitiveDataRedactor.Redact(description);

    public sealed record MinimalHealthResponse(string Status, DateTimeOffset TimestampUtc);

    public sealed record DetailedHealthResponse(
        string Status,
        string Service,
        string Version,
        string Commit,
        string Environment,
        string Slot,
        DateTimeOffset TimestampUtc,
        double TotalDurationMs,
        IReadOnlyList<HealthCheckEntry> Checks);

    public sealed record HealthCheckEntry(
        string Name,
        string Status,
        string? Description,
        double DurationMs,
        IReadOnlyList<string> Tags);
}
