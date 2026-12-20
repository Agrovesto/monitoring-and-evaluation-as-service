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
            var sharedDb = scope.ServiceProvider.GetRequiredService<DataContext>();
            var monevalDb = scope.ServiceProvider.GetRequiredService<MonevalDataContext>();

            if (!await sharedDb.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false))
            {
                stopwatch.Stop();
                return new HealthCheckResult(FailureStatus,
                    "Shared Nomaos database is not reachable.",
                    data: new Dictionary<string, object> { ["duration_ms"] = stopwatch.ElapsedMilliseconds });
            }

            if (!await monevalDb.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false))
            {
                stopwatch.Stop();
                return new HealthCheckResult(FailureStatus,
                    "Dedicated Moneval database is not reachable.",
                    data: new Dictionary<string, object> { ["duration_ms"] = stopwatch.ElapsedMilliseconds });
            }

            await sharedDb.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken)
                .ConfigureAwait(false);
            await monevalDb.Database.ExecuteSqlRawAsync("SELECT 1", cancellationToken)
                .ConfigureAwait(false);

            stopwatch.Stop();

            var data = new Dictionary<string, object>
            {
                ["shared_provider"] = sharedDb.Database.ProviderName ?? "unknown",
                ["moneval_provider"] = monevalDb.Database.ProviderName ?? "unknown",
                ["duration_ms"] = stopwatch.ElapsedMilliseconds
            };

            return HealthCheckResult.Healthy(
                "Shared Nomaos and dedicated Moneval databases are reachable.", data);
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
