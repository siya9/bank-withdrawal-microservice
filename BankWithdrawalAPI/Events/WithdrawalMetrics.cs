using System.Diagnostics.Metrics;

namespace Bank.Withdrawals.Events;

/// <summary>Business and operational metrics, exported through OpenTelemetry.</summary>
public sealed class WithdrawalMetrics
{
    public const string MeterName = "Bank.Withdrawals";

    private readonly Counter<long> _withdrawals;
    private readonly Counter<long> _replays;
    private readonly Counter<long> _published;
    private readonly Counter<long> _publishFailures;

    public WithdrawalMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _withdrawals = meter.CreateCounter<long>("bank.withdrawals", description: "Withdrawals by outcome");
        _replays = meter.CreateCounter<long>("bank.withdrawals.replayed", description: "Idempotent retries served from the record");
        _published = meter.CreateCounter<long>("bank.outbox.published");
        _publishFailures = meter.CreateCounter<long>("bank.outbox.publish_failures");
    }

    public void WithdrawalProcessed(string outcome) =>
        _withdrawals.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Replayed() => _replays.Add(1);
    public void EventPublished() => _published.Add(1);
    public void EventPublishFailed() => _publishFailures.Add(1);
}
