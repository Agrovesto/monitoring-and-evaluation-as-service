using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>
/// Reports the outbox backlog: this service's <c>MonevalSnsOutboxDispatcher</c> only publishes
/// messages where <c>Source == "monitoring-evaluation"</c>, so a growing backlog means SNS
/// or the dispatcher is unhealthy.
/// </summary>
public sealed class OutboxQueueHealthCheck(
    IServiceScopeFactory scopeFactory,
    IOptions<ProbeOptions> probeOptions,
    ILogger<OutboxQueueHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var options = probeOptions.Value.Outbox;
        if (!options.Enabled)
        {
            return HealthCheckResult.Healthy("Outbox probe disabled.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MonevalDataContext>();

            var pending = await db.OutboxMessages
                .CountAsync(message => !message.IsProcessed && message.Source == "monitoring-evaluation",
                    timeout.Token).ConfigureAwait(false);

            var retrying = await db.OutboxMessages
                .CountAsync(message => !message.IsProcessed
                                       && message.Source == "monitoring-evaluation"
                                       && message.Attempts > 0,
                    timeout.Token).ConfigureAwait(false);

            var oldest = await db.OutboxMessages
                .Where(message => !message.IsProcessed && message.Source == "monitoring-evaluation")
                .OrderBy(message => message.CreatedOn)
                .Select(message => (DateTime?)message.CreatedOn)
                .FirstOrDefaultAsync(timeout.Token).ConfigureAwait(false);

            var lagSeconds = oldest is null ? 0 : (DateTime.UtcNow - oldest.Value).TotalSeconds;

            var data = new Dictionary<string, object>
            {
                ["pending"] = pending,
                ["retrying"] = retrying,
                ["oldest_pending_utc"] = oldest?.ToString("O") ?? "none",
                ["lag_seconds"] = Math.Round(lagSeconds, 1)
            };

            if (pending >= options.PendingThreshold || retrying >= options.FailedThreshold)
            {
                return HealthCheckResult.Degraded(
                    $"Outbox backlog: {pending} pending, {retrying} retrying.", data: data);
            }

            return HealthCheckResult.Healthy($"Outbox healthy: {pending} pending.", data);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Outbox health probe timed out after {Timeout}s", options.TimeoutSeconds);
            return HealthCheckResult.Degraded("Outbox probe timed out.");
        }
        catch (SqlException ex) when (ex.Number is 208 or 207)
        {
            // A missing table/column is a schema deployment failure, not a transient
            // backlog condition. Do not allow readiness to pass with a broken dispatcher.
            logger.LogError(ex, "Outbox database schema is missing or incompatible");
            return HealthCheckResult.Unhealthy("Outbox database schema is not ready.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Outbox health probe failed");
            return HealthCheckResult.Degraded("Outbox probe could not be completed.");
        }
    }
}
