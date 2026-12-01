using System.Data.Common;
using Bank.Withdrawals.Domain;
using Dapper;

namespace Bank.Withdrawals.Persistence;

public sealed class AccountRepository
{
    private sealed record AccountRow(long Id, decimal Balance, string Status);

    /// <summary>
    /// Reads the account and holds an update lock on its row until the transaction ends.
    /// Concurrent withdrawals on the same account queue here, so every rule
    /// (status, limits, funds) is checked against a balance nobody else can change.
    /// UPDLOCK (not a plain shared lock) prevents two readers deadlocking when both
    /// later try to update. ROWLOCK keeps other accounts unaffected.
    /// </summary>
    public async Task<AccountSnapshot?> GetForUpdateAsync(long accountId, DbTransaction tx, CancellationToken ct)
    {
        var row = await tx.Connection!.QuerySingleOrDefaultAsync<AccountRow>(new CommandDefinition(
            "SELECT id, balance, status FROM accounts WITH (UPDLOCK, ROWLOCK) WHERE id = @accountId",
            new { accountId }, tx, cancellationToken: ct));

        return row is null
            ? null
            : new AccountSnapshot(row.Id, row.Balance, Enum.Parse<AccountStatus>(row.Status, ignoreCase: true));
    }

    /// <summary>Debits the (already locked) account and returns the new balance.</summary>
    public Task<decimal> DebitAsync(long accountId, decimal amount, DbTransaction tx, CancellationToken ct) =>
        tx.Connection!.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "UPDATE accounts SET balance = balance - @amount OUTPUT inserted.balance WHERE id = @accountId",
            new { accountId, amount }, tx, cancellationToken: ct));
}
