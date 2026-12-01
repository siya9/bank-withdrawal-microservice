using System.Globalization;
using System.Text.Json;
using Bank.Withdrawals.Api;
using Bank.Withdrawals.Controllers;
using Bank.Withdrawals.Domain;
using Bank.Withdrawals.Events;

namespace Bank.Withdrawals.Tests;

public sealed class DomainTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static Withdrawal Completed(decimal amount = 100.50m) => new(
        Id: Guid.NewGuid(),
        IdempotencyKey: "key-00000001",
        AccountId: 7,
        Amount: amount,
        Status: WithdrawalStatus.Completed,
        RejectionReason: null,
        BalanceAfter: 899.50m,
        CreatedAt: new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Retry_with_same_account_and_amount_matches()
    {
        Assert.True(Completed().Matches(new WithdrawCommand(7, 100.50m, "key-00000001")));
    }

    [Theory]
    [InlineData(8L, "100.50")]
    [InlineData(7L, "100.51")]
    public void Retry_with_different_account_or_amount_does_not_match(long accountId, string amount)
    {
        var command = new WithdrawCommand(accountId, decimal.Parse(amount, CultureInfo.InvariantCulture), "key-00000001");

        Assert.False(Completed().Matches(command));
    }

    [Fact]
    public void Event_keeps_the_original_contract()
    {
        var withdrawal = Completed(amount: 100.5m);

        var e = WithdrawalCompletedEvent.From(withdrawal);

        Assert.Equal("100.50", e.Amount);                 // string, always two decimals
        Assert.Equal("SUCCESSFUL", e.Status);
        Assert.Equal(withdrawal.AccountId, e.AccountId);
        Assert.Equal(withdrawal.Id, e.WithdrawalId);
        Assert.Equal(WithdrawalCompletedEvent.Type, e.EventType);
        Assert.NotEqual(Guid.Empty, e.EventId);
    }

    [Fact]
    public void Event_amount_ignores_the_server_culture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("en-ZA");   // decimal separator is ","

            Assert.Equal("1234.50", WithdrawalCompletedEvent.From(Completed(1234.5m)).Amount);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Event_serialises_with_camel_case_fields()
    {
        var json = JsonSerializer.Serialize(WithdrawalCompletedEvent.From(Completed()), WebJson);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("100.50", doc.RootElement.GetProperty("amount").GetString());
        Assert.Equal(7, doc.RootElement.GetProperty("accountId").GetInt64());
        Assert.Equal("SUCCESSFUL", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void Response_does_not_expose_the_balance()
    {
        var properties = typeof(WithdrawalResponse).GetProperties().Select(p => p.Name);

        Assert.DoesNotContain(properties, name => name.Contains("Balance", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(RejectionReason.InsufficientFunds, "Insufficient funds")]
    [InlineData(RejectionReason.AccountNotActive, "not active")]
    [InlineData(RejectionReason.ExceedsPerTransactionLimit, "per-transaction limit")]
    [InlineData(RejectionReason.ExceedsDailyLimit, "daily withdrawal limit")]
    [InlineData((RejectionReason)99, "rejected")]
    public void Every_rejection_reason_has_a_client_message(RejectionReason reason, string expected)
    {
        Assert.Contains(expected, BankController.Describe(reason), StringComparison.Ordinal);
    }
}

public sealed class BusinessDayTests
{
    private static readonly TimeZoneInfo Sast = TimeZoneInfo.FindSystemTimeZoneById("Africa/Johannesburg");

    [Fact]
    public void Business_day_starts_at_midnight_SAST()
    {
        // 10:00 UTC on 1 Dec = 12:00 SAST; the day started at 00:00 SAST = 22:00 UTC on 30 Nov.
        var start = BusinessDay.Start(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), Sast);

        Assert.Equal(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero), start);
    }

    [Fact]
    public void Just_after_UTC_midnight_is_still_the_same_SAST_day()
    {
        // 23:30 UTC on 30 Nov = 01:30 SAST on 1 Dec, so the business day is 1 Dec.
        var start = BusinessDay.Start(new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeSpan.Zero), Sast);

        Assert.Equal(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero), start);
    }

    [Fact]
    public void Just_before_SAST_midnight_belongs_to_the_previous_day()
    {
        // 21:59 UTC on 30 Nov = 23:59 SAST on 30 Nov.
        var start = BusinessDay.Start(new DateTimeOffset(2026, 11, 30, 21, 59, 0, TimeSpan.Zero), Sast);

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 22, 0, 0, TimeSpan.Zero), start);
    }
}
