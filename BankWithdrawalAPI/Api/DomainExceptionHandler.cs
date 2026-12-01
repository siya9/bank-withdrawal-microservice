using Bank.Withdrawals.Domain;
using Microsoft.AspNetCore.Diagnostics;

namespace Bank.Withdrawals.Api;

/// <summary>Maps known domain exceptions to RFC 9457 ProblemDetails responses.</summary>
public sealed class DomainExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            AccountNotFoundException => (StatusCodes.Status404NotFound, "Account not found"),
            IdempotencyConflictException => (StatusCodes.Status409Conflict, "Idempotency key conflict"),
            // Request binding failures (missing required header, malformed JSON). Thrown rather than
            // returned in Development; mapping it keeps a 400 ProblemDetails in every environment.
            BadHttpRequestException bad => (bad.StatusCode, "Bad request"),
            _ => (0, "")
        };

        if (status == 0)
            return false; // let the default handler return a generic 500 without internals

        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = { Status = status, Title = title, Detail = exception.Message }
        });
    }
}
