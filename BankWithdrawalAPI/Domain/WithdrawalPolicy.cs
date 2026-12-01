namespace Bank.Withdrawals.Domain;

/// <summary>
/// Business validation for a withdrawal. Pure function: no database, clock or I/O,
/// so every rule can be unit-tested in isolation.
/// Rules are checked in order and the first failure is returned.
/// </summary>
public static class WithdrawalPolicy
{
    public static RejectionReason? Evaluate(
        AccountSnapshot account,
        decimal amount,
        decimal alreadyWithdrawnToday,
        WithdrawalLimits limits)
    {
        if (account.Status != AccountStatus.Active)
            return RejectionReason.AccountNotActive;

        if (amount > limits.MaxPerTransaction)
            return RejectionReason.ExceedsPerTransactionLimit;

        if (alreadyWithdrawnToday + amount > limits.DailyLimit)
            return RejectionReason.ExceedsDailyLimit;

        // The original business rule: the balance must cover the amount.
        if (account.Balance < amount)
            return RejectionReason.InsufficientFunds;

        return null;
    }
}
