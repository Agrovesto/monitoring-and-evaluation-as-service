using System.Data;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Agrovesto.Backend.Infrastructure.DB;
using Agrovesto.Backend.Infrastructure.Logic.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Persistence;

/// <summary>
/// Publishes only Moneval-owned outbox records from the dedicated Moneval database.
/// This avoids coupling service outbox delivery to the shared Nomaos identity database.
/// </summary>
public sealed class MonevalSnsOutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    IAmazonSimpleNotificationService sns,
    IOptions<OutboxOptions> options,
    ILogger<MonevalSnsOutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingMessagesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Unable to dispatch Moneval outbox messages for {Source}",
                    options.Value.Source);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task DispatchPendingMessagesAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.TopicArn))
        {
            logger.LogError(
                "Moneval outbox dispatcher is disabled because Outbox:TopicArn is not configured.");
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MonevalDataContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);

        if (!await TryAcquireSourceLockAsync(db, options.Value.Source, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogDebug(
                "Another Moneval outbox dispatcher currently owns the lock for source {Source}.",
                options.Value.Source);
            return;
        }

        var messages = await db.OutboxMessages
            .Where(message => !message.IsProcessed && message.Source == options.Value.Source)
            .OrderBy(message => message.CreatedOn)
            .Take(20)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            try
            {
                await sns.PublishAsync(new PublishRequest
                {
                    TopicArn = options.Value.TopicArn,
                    Message = message.Payload,
                    MessageAttributes = new Dictionary<string, MessageAttributeValue>
                    {
                        ["eventType"] = new() { DataType = "String", StringValue = message.EventType },
                        ["eventId"] = new() { DataType = "String", StringValue = message.Id.ToString() },
                        ["source"] = new() { DataType = "String", StringValue = message.Source ?? options.Value.Source }
                    }
                }, cancellationToken);

                message.IsProcessed = true;
                message.ProcessedOn = DateTime.UtcNow;
                message.LastError = null;
            }
            catch (Exception exception)
            {
                message.Attempts++;
                message.LastError = exception.Message;
                logger.LogWarning(exception, "Failed to publish Moneval outbox event {EventId}", message.Id);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> TryAcquireSourceLockAsync(
        MonevalDataContext db,
        string source,
        CancellationToken cancellationToken)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandType = CommandType.Text;
        command.CommandText = """
            DECLARE @lockResult int;
            EXEC @lockResult = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 0;
            SELECT @lockResult;
            """;

        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.Value = $"Agrovesto.Outbox.Dispatcher.{source}";
        command.Parameters.Add(parameter);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null && Convert.ToInt32(result) >= 0;
    }
}
