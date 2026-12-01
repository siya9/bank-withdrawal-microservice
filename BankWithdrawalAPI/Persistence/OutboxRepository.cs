using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Bank.Withdrawals.Events;
using Dapper;

namespace Bank.Withdrawals.Persistence;

public interface IOutboxRepository
{
    /// <summary>Must be called inside the same transaction as the business change.</summary>
    Task AppendAsync(WithdrawalCompletedEvent e, DbTransaction tx, CancellationToken ct);

    /// <summary>Claims the oldest unsent messages, skipping rows another relay instance holds.</summary>
    Task<IReadOnlyList<OutboxMessage>> LockNextBatchAsync(int batchSize, DbTransaction tx, CancellationToken ct);

    Task MarkPublishedAsync(long id, DateTimeOffset at, DbTransaction tx, CancellationToken ct);

    Task MarkFailedAsync(long id, string errorMessage, DbTransaction tx, CancellationToken ct);
}

public sealed class OutboxRepository : IOutboxRepository
{
    /// <summary>Matches the last_error NVARCHAR(1000) column.</summary>
    private const int MaxErrorLength = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task AppendAsync(WithdrawalCompletedEvent e, DbTransaction tx, CancellationToken ct) =>
        tx.RequiredConnection().ExecuteAsync(new CommandDefinition("""
            INSERT INTO outbox (event_id, event_type, aggregate_id, payload, created_at)
            VALUES (@EventId, @EventType, @AggregateId, @Payload, @CreatedAt)
            """,
            new
            {
                e.EventId,
                e.EventType,
                AggregateId = e.AccountId.ToString(CultureInfo.InvariantCulture),
                Payload = JsonSerializer.Serialize(e, Json),
                CreatedAt = e.OccurredAt.UtcDateTime
            }, tx, cancellationToken: ct));

    /// <remarks>
    /// READPAST skips rows another relay instance has locked, so several instances can
    /// run without sending the same message. (SQL Server's equivalent of PostgreSQL's
    /// FOR UPDATE SKIP LOCKED.)
    /// </remarks>
    public async Task<IReadOnlyList<OutboxMessage>> LockNextBatchAsync(int batchSize, DbTransaction tx, CancellationToken ct) =>
        (await tx.RequiredConnection().QueryAsync<OutboxMessage>(new CommandDefinition("""
            SELECT TOP (@batchSize) id AS Id, event_id AS EventId, event_type AS EventType,
                   aggregate_id AS AggregateId, payload AS Payload
              FROM outbox WITH (UPDLOCK, READPAST, ROWLOCK)
             WHERE published_at IS NULL
             ORDER BY id
            """,
            new { batchSize }, tx, cancellationToken: ct))).AsList();

    public Task MarkPublishedAsync(long id, DateTimeOffset at, DbTransaction tx, CancellationToken ct) =>
        tx.RequiredConnection().ExecuteAsync(new CommandDefinition(
            "UPDATE outbox SET published_at = @at, attempts = attempts + 1 WHERE id = @id",
            new { id, at = at.UtcDateTime }, tx, cancellationToken: ct));

    public Task MarkFailedAsync(long id, string errorMessage, DbTransaction tx, CancellationToken ct) =>
        tx.RequiredConnection().ExecuteAsync(new CommandDefinition(
            "UPDATE outbox SET attempts = attempts + 1, last_error = @error WHERE id = @id",
            new { id, error = errorMessage.Length > MaxErrorLength ? errorMessage[..MaxErrorLength] : errorMessage }, tx, cancellationToken: ct));
}
