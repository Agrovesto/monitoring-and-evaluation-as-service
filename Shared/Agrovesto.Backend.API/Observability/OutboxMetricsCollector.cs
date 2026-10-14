using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Agrovesto.Backend.Infrastructure.DB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Optional, off-by-default worker-visibility collector: periodically counts
/// pending outbox messages per source and exposes them as the
/// <c>nomaos.outbox.pending_messages</c> gauge. Bounded (30s cadence, small
/// grouped count query), cancellation-aware and failure-tolerant — a database
/// hiccup keeps the previous snapshot and is logged at warning level only.
/// Enabled via <c>Observability:OutboxMetricsEnabled</c>.
/// </summary>
public sealed class OutboxMetricsCollector : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxMetricsCollector> _logger;
    private readonly ConcurrentDictionary<string, long> _pendingBySource = new(StringComparer.Ordinal);

    public OutboxMetricsCollector(
        IServiceScopeFactory scopeFactory,
        Meter meter,
        ILogger<OutboxMetricsCollector> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;

        meter.CreateObservableGauge(
            PlatformTelemetry.OutboxPendingGaugeName,
            () => _pendingBySource.Select(
                kvp => new Measurement<long>(kvp.Value, new KeyValuePair<string, object?>("source", kvp.Key))),
            description: "Outbox messages awaiting dispatch, by source service.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CollectAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to collect outbox pending-message metrics; keeping previous snapshot.");
            }

            await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task CollectAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DataContext>();
        var counts = await context.OutboxMessages
            .Where(message => !message.IsProcessed)
            .GroupBy(message => message.Source)
            .Select(group => new { Source = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Replace the snapshot atomically (stale sources disappear).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in counts)
        {
            _pendingBySource[row.Source] = row.Count;
            seen.Add(row.Source);
        }
        foreach (var existing in _pendingBySource.Keys)
        {
            if (!seen.Contains(existing))
                _pendingBySource.TryRemove(existing, out _);
        }
    }
}
