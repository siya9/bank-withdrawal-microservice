using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;
using Bank.Withdrawals.Api;

namespace Bank.Withdrawals.Tests;

public sealed class RequestValidationTests
{
    private static readonly Regex KeyPattern = new(
        IdempotencyKey.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(IdempotencyKey.MatchTimeoutMilliseconds));

    private static List<ValidationResult> Validate(WithdrawalRequest request)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(request, new ValidationContext(request), results, validateAllProperties: true);
        return results;
    }

    [Theory]
    [InlineData("0.01")]
    [InlineData("100")]
    [InlineData("100.5")]
    [InlineData("100.50")]
    [InlineData("99999999999999999.99")]
    public void Accepts_valid_amounts(string amount)
    {
        var request = new WithdrawalRequest { AccountId = 1, Amount = decimal.Parse(amount, CultureInfo.InvariantCulture) };

        Assert.Empty(Validate(request));
    }

    [Theory]
    [InlineData("0", "greater than zero")]
    [InlineData("-5", "greater than zero")]
    [InlineData("1.005", "2 decimal places")]
    [InlineData("100000000000000000.00", "too large")]
    public void Rejects_invalid_amounts(string amount, string expectedMessage)
    {
        var request = new WithdrawalRequest { AccountId = 1, Amount = decimal.Parse(amount, CultureInfo.InvariantCulture) };

        var error = Assert.Single(Validate(request));
        Assert.Contains(expectedMessage, error.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(WithdrawalRequest.Amount), error.MemberNames);
    }

    [Fact]
    public void Requires_amount_and_account()
    {
        var errors = Validate(new WithdrawalRequest());

        Assert.Equal(2, errors.Count);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Rejects_non_positive_account_ids(long accountId)
    {
        var error = Assert.Single(Validate(new WithdrawalRequest { AccountId = accountId, Amount = 10m }));

        Assert.Contains(nameof(WithdrawalRequest.AccountId), error.MemberNames);
    }

    [Theory]
    [InlineData("demo-key-0001")]
    [InlineData("5f7a351b-a749-4564-a8ab-6c098e41e99b")]
    [InlineData("client:order_42.retry")]
    public void Idempotency_key_pattern_accepts_safe_keys(string key)
    {
        Assert.Matches(KeyPattern, key);
    }

    [Theory]
    [InlineData("key with spaces")]
    [InlineData("key\r\nX-Injected: 1")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("key'; DROP TABLE withdrawals;--")]
    public void Idempotency_key_pattern_rejects_unsafe_keys(string key)
    {
        Assert.DoesNotMatch(KeyPattern, key);
    }
}
