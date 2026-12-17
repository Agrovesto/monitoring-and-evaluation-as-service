using System.Diagnostics;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>
/// Probes the database through the application's own EF Core configuration, so it exercises
/// exactly the connection string, retry policy and provider the service uses in production.
/// </summary>
public sealed class DatabaseConnectivityHealthCheck(
    IServiceScopeFactory scopeFactory,
    IOptions<ProbeOptions> probeOptions,
    ILogger<DatabaseConnectivityHealthCheck> logger) : IHealthCheck
{
    private HealthStatus FailureStatus => probeOptions.Value.DatabaseFailureIsDegraded
        ? HealthStatus.Degraded
        : HealthStatus.Unhealthy;

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DataContext>();

            if (!await db.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false))
            {
                stopwatch.Stop();
                return new HealthCheckResult(FailureStatus,
                    "Database is not reachable with the configured connection string.",
                    data: new Dictionary<string, object> { ["duration_ms"] = stopwatch.ElapsedMilliseconds });
            }

            var serverVersion = await db.Database.ExecuteSqlRawAsync(
                "SELECT 1", cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();

            var provider = db.Database.ProviderName ?? "unknown";
            var data = new Dictionary<string, object>
            {
                ["provider"] = provider,
                ["duration_ms"] = stopwatch.ElapsedMilliseconds,
                ["command_result"] = serverVersion
            };

            return HealthCheckResult.Healthy($"Database reachable via {provider}.", data);
        }
        catch (OperationCanceledException ex)
        {
            stopwatch.Stop();
            logger.LogWarning(ex, "Database health probe cancelled");
            return new HealthCheckResult(FailureStatus, "Database health probe timed out.", ex);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            logger.LogWarning(ex, "Database health probe failed");
            return new HealthCheckResult(FailureStatus, "Database connectivity probe failed.", ex,
                new Dictionary<string, object> { ["duration_ms"] = stopwatch.ElapsedMilliseconds });
        }
    }
}
