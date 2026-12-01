using System.Data.Common;
using Bank.Withdrawals.Domain;
using Dapper;

namespace Bank.Withdrawals.Persistence;

public sealed class WithdrawalRepository(SqlConnectionFactory connections)
{
    private const string SelectColumns =
        "SELECT id, idempotency_key, account_id, amount, status, rejection_reason, balance_after, created_at FROM withdrawals";

    // snake_case columns map to these properties via Dapper's MatchNamesWithUnderscores (set in Program.cs).
    private sealed class WithdrawalRow
    {
        public Guid Id { get; init; }
        public string IdempotencyKey { get; init; } = "";
        public long AccountId { get; init; }
        public decimal Amount { get; init; }
        public string Status { get; init; } = "";
        public string? RejectionReason { get; init; }
        public decimal? BalanceAfter { get; init; }
        public DateTime CreatedAt { get; init; }

        public Withdrawal ToDomain() => new(
            Id, IdempotencyKey, AccountId, Amount,
            Enum.Parse<WithdrawalStatus>(Status, ignoreCase: true),
            RejectionReason is null ? null : Enum.Parse<RejectionReason>(RejectionReason),
            BalanceAfter,
            new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)));
    }

    /// <summary>Throws a SqlException (2627) if the idempotency key was already used.</summary>
    public Task InsertAsync(Withdrawal w, DbTransaction tx, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(new CommandDefinition("""
            INSERT INTO withdrawals (id, idempotency_key, account_id, amount, status, rejection_reason, balance_after, created_at)
            VALUES (@Id, @IdempotencyKey, @AccountId, @Amount, @Status, @RejectionReason, @BalanceAfter, @CreatedAt)
            """,
            new
            {
                w.Id, w.IdempotencyKey, w.AccountId, w.Amount,
                Status = w.Status.ToString().ToUpperInvariant(),
                RejectionReason = w.RejectionReason?.ToString(),
                w.BalanceAfter,
                CreatedAt = w.CreatedAt.UtcDateTime
            }, tx, cancellationToken: ct));

    public async Task<Withdrawal?> FindByIdempotencyKeyAsync(string key, DbTransaction? tx, CancellationToken ct)
    {
        var sql = $"{SelectColumns} WHERE idempotency_key = @key";
        WithdrawalRow? row;
        if (tx is not null)
        {
            row = await tx.Connection!.QuerySingleOrDefaultAsync<WithdrawalRow>(
                new CommandDefinition(sql, new { key }, tx, cancellationToken: ct));
        }
        else
        {
            await using var conn = await connections.OpenAsync(ct);
            row = await conn.QuerySingleOrDefaultAsync<WithdrawalRow>(
                new CommandDefinition(sql, new { key }, cancellationToken: ct));
        }
        return row?.ToDomain();
    }

    public async Task<Withdrawal?> FindByIdAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await connections.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WithdrawalRow>(
            new CommandDefinition($"{SelectColumns} WHERE id = @id", new { id }, cancellationToken: ct));
        return row?.ToDomain();
    }

    /// <summary>Sum of completed withdrawals since <paramref name="fromUtc"/> (start of the business day).</summary>
    public Task<decimal> SumCompletedSinceAsync(long accountId, DateTimeOffset fromUtc, DbTransaction tx, CancellationToken ct) =>
        tx.Connection!.ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0)
              FROM withdrawals
             WHERE account_id = @accountId
               AND status = 'COMPLETED'
               AND created_at >= @fromUtc
            """,
            new { accountId, fromUtc = fromUtc.UtcDateTime }, tx, cancellationToken: ct));
}
