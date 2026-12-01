using System.ComponentModel.DataAnnotations;
using Bank.Withdrawals.Api;
using Bank.Withdrawals.Domain;
using Bank.Withdrawals.Persistence;
using Microsoft.AspNetCore.Mvc;

namespace Bank.Withdrawals.Controllers;

/// <summary>
/// Withdrawal API. Routes: POST api/bank/withdraw, GET api/bank/withdrawals/{id}.
/// [ApiController] runs DataAnnotations validation on the body and header and returns 400 on failure.
/// </summary>
[Route("api/[controller]")]
[ApiController]
[Produces("application/json")]
// Payment responses must never be stored by browsers or intermediaries.
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BankController(WithdrawalService service, IWithdrawalRepository withdrawals) : ControllerBase
{
    /// <summary>A withdrawal request is two small fields; anything larger is rejected before parsing.</summary>
    private const long MaxRequestBodyBytes = 4 * 1024;

    [HttpPost("withdraw")]
    [Consumes("application/json")]
    [RequestSizeLimit(MaxRequestBodyBytes)]
    [ProducesResponseType<WithdrawalResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<WithdrawalResponse>(StatusCodes.Status200OK)]          // idempotent replay
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]         // unknown account
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]         // key reused for different request
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)] // business rule rejected it
    public async Task<IActionResult> Withdraw(
        WithdrawalRequest request,
        [FromHeader(Name = IdempotencyKey.HeaderName)]
        [Required]
        [StringLength(IdempotencyKey.MaxLength, MinimumLength = IdempotencyKey.MinLength)]
        [RegularExpression(IdempotencyKey.Pattern,
            ErrorMessage = IdempotencyKey.PatternErrorMessage,
            MatchTimeoutInMilliseconds = IdempotencyKey.MatchTimeoutMilliseconds)]
        string idempotencyKey,
        CancellationToken ct)
    {
        // Validation has already run; AccountId and Amount are guaranteed present here.
        var command = new WithdrawCommand(request.AccountId!.Value, request.Amount!.Value, idempotencyKey);
        var (withdrawal, isReplay) = await service.WithdrawAsync(command, ct);
        var body = WithdrawalResponse.From(withdrawal);

        if (withdrawal.Status == WithdrawalStatus.Completed)
        {
            return isReplay
                ? Ok(body)
                : CreatedAtAction(nameof(GetWithdrawal), new { id = withdrawal.Id }, body);
        }

        // A rejected record always carries a reason (enforced by chk_withdrawals_reason in the database).
        var reason = withdrawal.RejectionReason
                     ?? throw new InvalidOperationException($"Rejected withdrawal {withdrawal.Id} has no rejection reason.");
        var problem = ProblemDetailsFactory.CreateProblemDetails(
            HttpContext,
            statusCode: StatusCodes.Status422UnprocessableEntity,
            title: "Withdrawal rejected",
            detail: Describe(reason));
        problem.Extensions["reason"] = reason.ToString();
        problem.Extensions["withdrawalId"] = withdrawal.Id;
        return UnprocessableEntity(problem);
    }

    /// <summary>Lets a client that lost the response check what happened (reconciliation).</summary>
    [HttpGet("withdrawals/{id:guid}")]
    [ProducesResponseType<WithdrawalResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWithdrawal(Guid id, CancellationToken ct) =>
        await withdrawals.FindByIdAsync(id, ct) is { } w
            ? Ok(WithdrawalResponse.From(w))
            : Problem(statusCode: StatusCodes.Status404NotFound, title: "Withdrawal not found");

    internal static string Describe(RejectionReason reason) => reason switch
    {
        RejectionReason.InsufficientFunds => "Insufficient funds for withdrawal.",
        RejectionReason.AccountNotActive => "The account is not active.",
        RejectionReason.ExceedsPerTransactionLimit => "The amount exceeds the per-transaction limit.",
        RejectionReason.ExceedsDailyLimit => "The amount exceeds the daily withdrawal limit.",
        _ => "The withdrawal was rejected."
    };
}
