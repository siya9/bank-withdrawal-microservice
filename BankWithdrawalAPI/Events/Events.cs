using System.Globalization;
using Bank.Withdrawals.Domain;

namespace Bank.Withdrawals.Events;

/// <summary>
/// Published to SNS after a withdrawal commits.
/// Keeps the original contract's fields (amount as a string, accountId as a number,
/// status "SUCCESSFUL") so existing consumers keep working; every other field is additive.
/// </summary>
public sealed record WithdrawalCompletedEvent(
    Guid EventId,               // consumers de-duplicate on this (delivery is at-least-once)
    string EventType,
    int SchemaVersion,
    DateTimeOffset OccurredAt,
    Guid WithdrawalId,
    long AccountId,
    string Amount,              // string keeps exact decimal precision for every consumer
    string Status)
{
    public const string Type = "bank.withdrawal.completed";

    public static WithdrawalCompletedEvent From(Withdrawal w) => new(
        EventId: Guid.NewGuid(),
        EventType: Type,
        SchemaVersion: 1,
        OccurredAt: w.CreatedAt,
        WithdrawalId: w.Id,
        AccountId: w.AccountId,
        // Invariant culture: on an en-ZA server, ToString() would give "100,50".
        Amount: w.Amount.ToString("0.00", CultureInfo.InvariantCulture),
        Status: "SUCCESSFUL");
}

/// <summary>A row claimed from the outbox table.</summary>
public sealed record OutboxMessage(long Id, Guid EventId, string EventType, string AggregateId, string Payload);

/// <summary>Abstraction over the message broker, so the relay can be tested without AWS.</summary>
public interface IEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}
