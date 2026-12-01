namespace Bank.Withdrawals.Domain;

public enum AccountStatus { Active, Frozen, Dormant, Closed }

public enum WithdrawalStatus { Completed, Rejected }

public enum RejectionReason
{
    AccountNotActive,
    ExceedsPerTransactionLimit,
    ExceedsDailyLimit,
    InsufficientFunds
}

/// <summary>The account as read (and row-locked) at the start of a withdrawal.</summary>
public sealed record AccountSnapshot(long Id, decimal Balance, AccountStatus Status);

public sealed record WithdrawalLimits(decimal MaxPerTransaction, decimal DailyLimit);

public sealed record WithdrawCommand(long AccountId, decimal Amount, string IdempotencyKey);

/// <summary>A single withdrawal attempt. Written once and never updated (audit record).</summary>
public sealed record Withdrawal(
    Guid Id,
    string IdempotencyKey,
    long AccountId,
    decimal Amount,
    WithdrawalStatus Status,
    RejectionReason? RejectionReason,
    decimal? BalanceAfter,
    DateTimeOffset CreatedAt)
{
    /// <summary>True when a retried request carries the same intent as this one.</summary>
    public bool Matches(WithdrawCommand cmd) => AccountId == cmd.AccountId && Amount == cmd.Amount;
}

public sealed record WithdrawalResult(Withdrawal Withdrawal, bool IsReplay);

public sealed class AccountNotFoundException(long accountId)
    : Exception($"Account {accountId} was not found.");

public sealed class IdempotencyConflictException(string key)
    : Exception($"Idempotency-Key '{key}' was already used for a different withdrawal.");
