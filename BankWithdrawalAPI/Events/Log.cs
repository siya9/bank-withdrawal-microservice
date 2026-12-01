using Bank.Withdrawals.Domain;

namespace Bank.Withdrawals.Events;

/// <summary>
/// Compile-time generated log messages: no boxing or message parsing per call, and a
/// stable EventId per message so dashboards and alerts can match on it.
/// Never log balances, full request bodies or anything a customer typed as free text.
/// </summary>
internal static partial class Log
{
    // 1000-1099: withdrawals
    [LoggerMessage(EventId = 1000, Level = LogLevel.Information,
        Message = "Withdrawal {WithdrawalId} {Status} {RejectionReason}")]
    public static partial void WithdrawalProcessed(
        this ILogger logger, Guid withdrawalId, WithdrawalStatus status, RejectionReason? rejectionReason);

    [LoggerMessage(EventId = 1001, Level = LogLevel.Information,
        Message = "Idempotent replay of withdrawal {WithdrawalId}")]
    public static partial void WithdrawalReplayed(this ILogger logger, Guid withdrawalId);

    // 1100-1199: outbox relay
    [LoggerMessage(EventId = 1100, Level = LogLevel.Error, Message = "Outbox relay cycle failed")]
    public static partial void OutboxCycleFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Information,
        Message = "Outbox relay recovered after {Failures} failed cycle(s)")]
    public static partial void OutboxRecovered(this ILogger logger, int failures);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning,
        Message = "Outbox relay retrying in {Delay} ({Failures} failed cycle(s) in a row)")]
    public static partial void OutboxRetrying(this ILogger logger, TimeSpan delay, int failures);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Warning,
        Message = "Publishing outbox message {OutboxId} ({EventId}) failed")]
    public static partial void OutboxPublishFailed(this ILogger logger, Exception exception, long outboxId, Guid eventId);
}
