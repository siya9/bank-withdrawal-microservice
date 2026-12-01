using System.Data.Common;
using Bank.Withdrawals.Domain;
using Dapper;

namespace Bank.Withdrawals.Persistence;

public interface IAccountRepository
{
    /// <summary>
    /// Reads the account and holds an update lock on its row until the transaction ends.
    /// Returns null when the account does not exist.
    /// </summary>
    Task<AccountSnapshot?> GetForUpdateAsync(long accountId, DbTransaction tx, CancellationToken ct);

    /// <summary>Debits the (already locked) account and returns the new balance.</summary>
    Task<decimal> DebitAsync(long accountId, decimal amount, DbTransaction tx, CancellationToken ct);
}

public sealed class AccountRepository : IAccountRepository
{
    private sealed record AccountRow(long Id, decimal Balance, string Status);

    /// <remarks>
    /// Concurrent withdrawals on the same account queue on this lock, so every rule
    /// (status, limits, funds) is checked against a balance nobody else can change.
    /// UPDLOCK (not a plain shared lock) prevents two readers deadlocking when both
    /// later try to update. ROWLOCK keeps other accounts unaffected.
    /// </remarks>
    public async Task<AccountSnapshot?> GetForUpdateAsync(long accountId, DbTransaction tx, CancellationToken ct)
    {
        var row = await tx.RequiredConnection().QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
            "SELECT id AS Id, balance AS Balance, status AS Status FROM accounts WITH (UPDLOCK, ROWLOCK) WHERE id = @accountId",
            new { accountId }, tx, cancellationToken: ct));

        // Enum.Parse throws on an unknown status: fail closed rather than debit an account in an unexpected state.
        return row is null
            ? null
            : new AccountSnapshot(row.Id, row.Balance, Enum.Parse<AccountStatus>(row.Status, ignoreCase: true));
    }

    /// <remarks>
    /// The WHERE clause re-checks the balance as a second guard next to the
    /// chk_accounts_balance_non_negative constraint: if the row somehow does not
    /// cover the amount, no row is updated and the debit fails instead of overdrawing.
    /// </remarks>
    public async Task<decimal> DebitAsync(long accountId, decimal amount, DbTransaction tx, CancellationToken ct)
    {
        var balanceAfter = await tx.RequiredConnection().QuerySingleOrDefaultAsync<decimal?>(new CommandDefinition(
            """
            UPDATE accounts
               SET balance = balance - @amount
            OUTPUT inserted.balance
             WHERE id = @accountId
               AND balance >= @amount
            """,
            new { accountId, amount }, tx, cancellationToken: ct));

        return balanceAfter
               ?? throw new InvalidOperationException($"Debit of account {accountId} was not applied: balance does not cover the amount.");
    }
}

internal static class DbTransactionExtensions
{
    /// <summary>The connection a live transaction belongs to; null only after the transaction has completed.</summary>
    public static DbConnection RequiredConnection(this DbTransaction tx) =>
        tx.Connection ?? throw new InvalidOperationException("The transaction has already completed.");
}
