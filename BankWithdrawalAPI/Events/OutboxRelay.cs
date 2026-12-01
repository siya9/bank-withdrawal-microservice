using Bank.Withdrawals.Options;
using Bank.Withdrawals.Persistence;
using Microsoft.Extensions.Options;

namespace Bank.Withdrawals.Events;

/// <summary>
/// Sends committed outbox messages to SNS. If SNS is down, messages wait in the
/// table and are retried; nothing is lost and the withdrawal itself is not affected.
/// Delivery is at-least-once, so consumers de-duplicate on EventId.
/// </summary>
public sealed class OutboxRelay(
    SqlConnectionFactory connections,
    IOutboxRepository outbox,
    IEventPublisher publisher,
    IOptions<OutboxOptions> options,
    TimeProvider time,
    WithdrawalMetrics metrics,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    private readonly OutboxOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool succeeded;
            try
            {
                succeeded = await RelayBatchAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Database down, etc. Never let one bad cycle kill the relay; back off and retry.
                logger.OutboxCycleFailed(ex);
                succeeded = false;
            }

            // Exponential backoff while failing: if SNS (or the DB) is down, retrying every
            // second only floods it and the logs. One success resets to the normal poll interval.
            if (succeeded)
            {
                if (consecutiveFailures > 0)
                    logger.OutboxRecovered(consecutiveFailures);
                consecutiveFailures = 0;
            }
            else
            {
                consecutiveFailures++;
            }

            // Random.Shared is only used for retry jitter, never for anything security-related.
            var jitter = Random.Shared.NextDouble();
            var delay = OutboxBackoff.NextDelay(consecutiveFailures, _options.PollInterval, _options.MaxRetryDelay, jitter);

            if (consecutiveFailures > 0)
                logger.OutboxRetrying(delay, consecutiveFailures);

            try
            {
                await Task.Delay(delay, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break; // shutting down
            }
        }
    }

    /// <returns>false if a message failed to publish (the relay should back off).</returns>
    private async Task<bool> RelayBatchAsync(CancellationToken ct)
    {
        var succeeded = true;
        await using var conn = await connections.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        foreach (var message in await outbox.LockNextBatchAsync(_options.BatchSize, tx, ct))
        {
            try
            {
                await publisher.PublishAsync(message, ct);
                await outbox.MarkPublishedAsync(message.Id, time.GetUtcNow(), tx, ct);
                metrics.EventPublished();
            }
            // Filter on our own token, not the exception type: an HTTP timeout inside the AWS SDK
            // surfaces as TaskCanceledException and must count as a failed publish, not a shutdown.
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await outbox.MarkFailedAsync(message.Id, ex.Message, tx, ct);
                metrics.EventPublishFailed();
                logger.OutboxPublishFailed(ex, message.Id, message.EventId);
                succeeded = false;
                // Stop here so later events are not sent ahead of this one (keeps per-account order).
                break;
            }
        }

        await tx.CommitAsync(ct);
        return succeeded;
    }
}
