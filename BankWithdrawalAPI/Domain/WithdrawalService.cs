using Bank.Withdrawals.Events;
using Bank.Withdrawals.Options;
using Bank.Withdrawals.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Bank.Withdrawals.Domain;

/// <summary>
/// Orchestrates a withdrawal. In one database transaction it:
///   1. returns the stored result if this Idempotency-Key was seen before,
///   2. locks the account row,
///   3. applies the business rules (WithdrawalPolicy),
///   4. debits the account, writes the audit record and the outbox event.
/// Either all of step 4 commits, or none of it does.
/// </summary>
public sealed class WithdrawalService(
    SqlConnectionFactory connections,
    IAccountRepository accounts,
    IWithdrawalRepository withdrawals,
    IOutboxRepository outbox,
    IOptions<WithdrawalLimitsOptions> limitsOptions,
    TimeProvider time,
    WithdrawalMetrics metrics,
    ILogger<WithdrawalService> logger)
{
    private const string IdempotencyKeyConstraint = "uq_withdrawals_idempotency_key";

    private readonly WithdrawalLimits _limits = new(limitsOptions.Value.MaxPerTransaction, limitsOptions.Value.DailyLimit);
    private readonly TimeZoneInfo _businessZone = TimeZoneInfo.FindSystemTimeZoneById(limitsOptions.Value.BusinessTimeZone);

    public async Task<WithdrawalResult> WithdrawAsync(WithdrawCommand cmd, CancellationToken ct)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["AccountId"] = cmd.AccountId,
            ["IdempotencyKey"] = cmd.IdempotencyKey
        });

        try
        {
            return await WithdrawInTransactionAsync(cmd, ct);
        }
        catch (SqlException ex) when (IsIdempotencyKeyViolation(ex))
        {
            // Two requests with the same key raced. The other one committed first and ours
            // rolled back (including its debit), so return the winner's result.
            var existing = await withdrawals.FindByIdempotencyKeyAsync(cmd.IdempotencyKey, tx: null, ct)
                           ?? throw new InvalidOperationException("Idempotency record vanished after a unique violation.", ex);
            return Replay(existing, cmd);
        }
    }

    private static bool IsIdempotencyKeyViolation(SqlException ex) =>
        ex.Number is 2627 or 2601   // unique constraint / unique index violation
        && ex.Message.Contains(IdempotencyKeyConstraint, StringComparison.Ordinal);

    private async Task<WithdrawalResult> WithdrawInTransactionAsync(WithdrawCommand cmd, CancellationToken ct)
    {
        await using var conn = await connections.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = await withdrawals.FindByIdempotencyKeyAsync(cmd.IdempotencyKey, tx, ct);
        if (existing is not null)
            return Replay(existing, cmd);

        var account = await accounts.GetForUpdateAsync(cmd.AccountId, tx, ct)
                      ?? throw new AccountNotFoundException(cmd.AccountId);

        var now = time.GetUtcNow();
        var withdrawnToday = await withdrawals.SumCompletedSinceAsync(cmd.AccountId, StartOfBusinessDay(now), tx, ct);

        var rejection = WithdrawalPolicy.Evaluate(account, cmd.Amount, withdrawnToday, _limits);

        Withdrawal withdrawal;
        if (rejection is null)
        {
            var balanceAfter = await accounts.DebitAsync(cmd.AccountId, cmd.Amount, tx, ct);
            withdrawal = new Withdrawal(Guid.NewGuid(), cmd.IdempotencyKey, cmd.AccountId, cmd.Amount,
                WithdrawalStatus.Completed, null, balanceAfter, now);
            await withdrawals.InsertAsync(withdrawal, tx, ct);
            await outbox.AppendAsync(WithdrawalCompletedEvent.From(withdrawal), tx, ct);
        }
        else
        {
            // Rejections are recorded too: needed for audit, disputes and fraud analysis.
            withdrawal = new Withdrawal(Guid.NewGuid(), cmd.IdempotencyKey, cmd.AccountId, cmd.Amount,
                WithdrawalStatus.Rejected, rejection, null, now);
            await withdrawals.InsertAsync(withdrawal, tx, ct);
        }

        // Once every write has succeeded, the commit is not cancellable: a client disconnecting
        // at this point must not leave the outcome ambiguous. The client recovers the result by
        // retrying with the same Idempotency-Key or calling GET /withdrawals/{id}.
        await tx.CommitAsync(CancellationToken.None);

        logger.WithdrawalProcessed(withdrawal.Id, withdrawal.Status, withdrawal.RejectionReason);
        metrics.WithdrawalProcessed(rejection?.ToString() ?? nameof(WithdrawalStatus.Completed));

        return new WithdrawalResult(withdrawal, IsReplay: false);
    }

    private WithdrawalResult Replay(Withdrawal existing, WithdrawCommand cmd)
    {
        if (!existing.Matches(cmd))
            throw new IdempotencyConflictException(cmd.IdempotencyKey);

        logger.WithdrawalReplayed(existing.Id);
        metrics.Replayed();
        return new WithdrawalResult(existing, IsReplay: true);
    }

    /// <summary>Midnight in the bank's time zone (SAST), expressed in UTC.</summary>
    private DateTimeOffset StartOfBusinessDay(DateTimeOffset nowUtc) => BusinessDay.Start(nowUtc, _businessZone);
}

/// <summary>Business-day arithmetic. Pure, so it can be tested with any time zone.</summary>
public static class BusinessDay
{
    /// <summary>Start (local midnight) of the business day containing <paramref name="instant"/>, in UTC.</summary>
    public static DateTimeOffset Start(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return new DateTimeOffset(local.Date, local.Offset).ToUniversalTime();
    }
}
