using System.ComponentModel.DataAnnotations;
using Bank.Withdrawals.Domain;

namespace Bank.Withdrawals.Api;

/// <summary>
/// Input validation only: is the request well-formed?
/// Business rules (limits, funds, account status) live in WithdrawalPolicy,
/// because they need account data and must run inside the transaction.
/// Validated automatically by [ApiController] model validation in BankController.
/// </summary>
public sealed class WithdrawalRequest
{
    // Nullable so a missing field fails [Required] instead of silently becoming 0.
    [Required]
    [Range(1, long.MaxValue, ErrorMessage = "accountId must be a positive number.")]
    public long? AccountId { get; init; }

    [Required]
    [MoneyAmount]
    public decimal? Amount { get; init; }
}

/// <summary>A positive amount with at most two decimal places (cents).</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class MoneyAmountAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext context) => value switch
    {
        null => ValidationResult.Success, // [Required] reports missing values
        decimal d when d <= 0 => new ValidationResult("amount must be greater than zero.", [context.MemberName!]),
        decimal d when d != decimal.Round(d, 2) => new ValidationResult("amount cannot have more than 2 decimal places.", [context.MemberName!]),
        decimal => ValidationResult.Success,
        _ => new ValidationResult("amount must be a number.", [context.MemberName!])
    };
}

public sealed record WithdrawalResponse(
    Guid WithdrawalId,
    long AccountId,
    decimal Amount,
    string Status,
    string? RejectionReason,
    DateTimeOffset ProcessedAt)
{
    public static WithdrawalResponse From(Withdrawal w) => new(
        w.Id, w.AccountId, w.Amount, w.Status.ToString(), w.RejectionReason?.ToString(), w.CreatedAt);
}
