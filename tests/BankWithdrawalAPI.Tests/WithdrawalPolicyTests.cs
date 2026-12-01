using Bank.Withdrawals.Domain;

namespace Bank.Withdrawals.Tests;

public sealed class WithdrawalPolicyTests
{
    private static readonly WithdrawalLimits Limits = new(MaxPerTransaction: 50_000m, DailyLimit: 100_000m);

    private static AccountSnapshot Account(decimal balance, AccountStatus status = AccountStatus.Active) =>
        new(Id: 1, Balance: balance, Status: status);

    [Fact]
    public void Approves_when_balance_and_limits_allow_it()
    {
        Assert.Null(WithdrawalPolicy.Evaluate(Account(1_000m), 100m, alreadyWithdrawnToday: 0m, Limits));
    }

    [Fact]
    public void Approves_withdrawing_the_exact_balance()
    {
        Assert.Null(WithdrawalPolicy.Evaluate(Account(100.50m), 100.50m, 0m, Limits));
    }

    [Fact]
    public void Rejects_when_balance_is_one_cent_short()
    {
        Assert.Equal(RejectionReason.InsufficientFunds,
            WithdrawalPolicy.Evaluate(Account(100.49m), 100.50m, 0m, Limits));
    }

    [Theory]
    [InlineData(AccountStatus.Frozen)]
    [InlineData(AccountStatus.Dormant)]
    [InlineData(AccountStatus.Closed)]
    public void Rejects_accounts_that_are_not_active(AccountStatus status)
    {
        Assert.Equal(RejectionReason.AccountNotActive,
            WithdrawalPolicy.Evaluate(Account(1_000m, status), 10m, 0m, Limits));
    }

    [Fact]
    public void Approves_exactly_the_per_transaction_limit()
    {
        Assert.Null(WithdrawalPolicy.Evaluate(Account(1_000_000m), 50_000m, 0m, Limits));
    }

    [Fact]
    public void Rejects_one_cent_over_the_per_transaction_limit()
    {
        Assert.Equal(RejectionReason.ExceedsPerTransactionLimit,
            WithdrawalPolicy.Evaluate(Account(1_000_000m), 50_000.01m, 0m, Limits));
    }

    [Fact]
    public void Approves_reaching_the_daily_limit_exactly()
    {
        Assert.Null(WithdrawalPolicy.Evaluate(Account(1_000_000m), 50_000m, alreadyWithdrawnToday: 50_000m, Limits));
    }

    [Fact]
    public void Rejects_one_cent_over_the_daily_limit()
    {
        Assert.Equal(RejectionReason.ExceedsDailyLimit,
            WithdrawalPolicy.Evaluate(Account(1_000_000m), 0.01m, alreadyWithdrawnToday: 100_000m, Limits));
    }

    [Fact]
    public void Checks_account_status_before_funds()
    {
        // A frozen account with no money reports the status, not the balance.
        Assert.Equal(RejectionReason.AccountNotActive,
            WithdrawalPolicy.Evaluate(Account(0m, AccountStatus.Frozen), 10m, 0m, Limits));
    }

    [Fact]
    public void Checks_limits_before_funds()
    {
        Assert.Equal(RejectionReason.ExceedsPerTransactionLimit,
            WithdrawalPolicy.Evaluate(Account(0m), 60_000m, 0m, Limits));
    }
}
