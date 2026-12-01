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

/// <summary>
/// A positive amount with at most two decimal places (cents) that fits the
/// DECIMAL(19, 2) money columns. Without the upper bound an oversized amount would
/// reach SQL Server and fail with an arithmetic overflow (500) instead of a 400.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class MoneyAmountAttribute : ValidationAttribute
{
    /// <summary>Largest value a DECIMAL(19, 2) column can hold.</summary>
    public const decimal MaxAmount = 99_999_999_999_999_999.99m;

    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        string[] members = validationContext.MemberName is { } name ? [name] : [];
        return value switch
        {
            null => ValidationResult.Success, // [Required] reports missing values
            decimal d when d <= 0 => new ValidationResult("amount must be greater than zero.", members),
            decimal d when d > MaxAmount => new ValidationResult("amount is too large.", members),
            decimal d when d != decimal.Round(d, 2) => new ValidationResult("amount cannot have more than 2 decimal places.", members),
            decimal => ValidationResult.Success,
            _ => new ValidationResult("amount must be a number.", members)
        };
    }
}

/// <summary>Rules for the Idempotency-Key request header.</summary>
public static class IdempotencyKey
{
    public const string HeaderName = "Idempotency-Key";
    public const int MinLength = 8;
    public const int MaxLength = 64;

    /// <summary>
    /// Letters, digits and <c>. _ : -</c> only (UUIDs and typical client keys fit).
    /// Restricting the character set keeps control characters and markup out of
    /// logs, the database and error responses (log-forging and injection defence).
    /// </summary>
    public const string Pattern = "^[A-Za-z0-9._:-]+$";

    public const string PatternErrorMessage =
        "Idempotency-Key may contain only letters, digits and the characters . _ : -";

    /// <summary>Regex timeout, so a pathological input can never stall a request thread.</summary>
    public const int MatchTimeoutMilliseconds = 100;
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
