using System.Data.Common;
using Bank.Withdrawals.Domain;
using Dapper;

namespace Bank.Withdrawals.Persistence;

public interface IWithdrawalRepository
{
    /// <summary>Throws a SqlException (2627) if the idempotency key was already used.</summary>
    Task InsertAsync(Withdrawal w, DbTransaction tx, CancellationToken ct);

    /// <summary>Looks up by key inside <paramref name="tx"/>, or on a new connection when it is null.</summary>
    Task<Withdrawal?> FindByIdempotencyKeyAsync(string key, DbTransaction? tx, CancellationToken ct);

    Task<Withdrawal?> FindByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Sum of completed withdrawals since <paramref name="fromUtc"/> (start of the business day).</summary>
    Task<decimal> SumCompletedSinceAsync(long accountId, DateTimeOffset fromUtc, DbTransaction tx, CancellationToken ct);
}

public sealed class WithdrawalRepository(SqlConnectionFactory connections) : IWithdrawalRepository
{
    // Column aliases match WithdrawalRow's constructor, in order, so Dapper maps by constructor.
    private const string SelectColumns = """
        SELECT id AS Id, idempotency_key AS IdempotencyKey, account_id AS AccountId, amount AS Amount,
               status AS Status, rejection_reason AS RejectionReason, balance_after AS BalanceAfter,
               created_at AS CreatedAt
          FROM withdrawals
        """;

    private sealed record WithdrawalRow(
        Guid Id,
        string IdempotencyKey,
        long AccountId,
        decimal Amount,
        string Status,
        string? RejectionReason,
        decimal? BalanceAfter,
        DateTime CreatedAt)
    {
        public Withdrawal ToDomain() => new(
            Id, IdempotencyKey, AccountId, Amount,
            Enum.Parse<WithdrawalStatus>(Status, ignoreCase: true),
            RejectionReason is null ? null : Enum.Parse<RejectionReason>(RejectionReason),
            BalanceAfter,
            new DateTimeOffset(DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc)));
    }

    public Task InsertAsync(Withdrawal w, DbTransaction tx, CancellationToken ct) =>
        tx.RequiredConnection().ExecuteAsync(new CommandDefinition("""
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
        const string sql = SelectColumns + " WHERE idempotency_key = @key";
        WithdrawalRow? row;
        if (tx is not null)
        {
            row = await tx.RequiredConnection().QuerySingleOrDefaultAsync<WithdrawalRow>(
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
        const string sql = SelectColumns + " WHERE id = @id";
        await using var conn = await connections.OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WithdrawalRow>(
            new CommandDefinition(sql, new { id }, cancellationToken: ct));
        return row?.ToDomain();
    }

    public Task<decimal> SumCompletedSinceAsync(long accountId, DateTimeOffset fromUtc, DbTransaction tx, CancellationToken ct) =>
        tx.RequiredConnection().ExecuteScalarAsync<decimal>(new CommandDefinition("""
            SELECT COALESCE(SUM(amount), 0)
              FROM withdrawals
             WHERE account_id = @accountId
               AND status = 'COMPLETED'
               AND created_at >= @fromUtc
            """,
            new { accountId, fromUtc = fromUtc.UtcDateTime }, tx, cancellationToken: ct));
}
