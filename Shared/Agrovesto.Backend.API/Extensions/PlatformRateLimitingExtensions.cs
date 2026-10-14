using System.Threading.RateLimiting;
using Agrovesto.Backend.API.Observability;

namespace Agrovesto.Backend.API.Extensions;

public sealed class PlatformRateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public bool Enabled { get; set; } = true;
    public int PermitLimit { get; set; } = 600;
    public int WindowSeconds { get; set; } = 60;
    public string[] BypassedPathPrefixes { get; set; } = ["/health", "/status"];
}

/// <summary>
/// Cross-cutting, per-client-IP rate limiting with HTTP 429 responses.
/// Operational probe paths (/health, /status) are intentionally bypassed so
/// load balancers and deploy verification are never throttled by traffic
/// rate limits. Client identity is the effective remote IP (which honors
/// the forwarded-headers middleware when proxy trust is configured).
/// </summary>
public static class PlatformRateLimitingExtensions
{
    public static IServiceCollection AddPlatformRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = configuration
            .GetSection(PlatformRateLimitingOptions.SectionName)
            .Get<PlatformRateLimitingOptions>() ?? new PlatformRateLimitingOptions();

        if (!options.Enabled)
            return services;

        var permitLimit = Math.Max(1, options.PermitLimit);
        var window = TimeSpan.FromSeconds(Math.Max(1, options.WindowSeconds));
        var bypass = new PathExclusionMatcher(options.BypassedPathPrefixes);

        services.AddRateLimiter(rateLimiterOptions =>
        {
            rateLimiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            rateLimiterOptions.OnRejected = static (context, cancellationToken) =>
            {
                context.HttpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                        ? retryAfter.TotalSeconds
                        : 60)).ToString();
                return ValueTask.CompletedTask;
            };
            rateLimiterOptions.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
                httpContext =>
                {
                    if (bypass.IsExcluded(httpContext.Request.Path.Value))
                        return RateLimitPartition.GetNoLimiter("operational");

                    var key = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                    return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = window,
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
                });
        });

        return services;
    }
}
