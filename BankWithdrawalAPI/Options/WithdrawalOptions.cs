using System.ComponentModel.DataAnnotations;

namespace Bank.Withdrawals.Options;

/// <summary>Business limits. Config-driven so they can change without a redeploy of code.</summary>
public sealed class WithdrawalLimitsOptions
{
    public const string Section = "Withdrawals:Limits";

    [Range(0.01, double.MaxValue)]
    public decimal MaxPerTransaction { get; init; }

    [Range(0.01, double.MaxValue)]
    public decimal DailyLimit { get; init; }

    /// <summary>The "day" for daily limits is the bank's business day, not UTC.</summary>
    [Required]
    public string BusinessTimeZone { get; init; } = "Africa/Johannesburg";
}

public sealed class EventPublishingOptions
{
    public const string Section = "Withdrawals:Events";

    [Required]
    public string TopicArn { get; init; } = "";

    /// <summary>When true, events are ordered per account and de-duplicated by SNS.</summary>
    public bool FifoTopic { get; init; }
}

public sealed class OutboxOptions
{
    public const string Section = "Withdrawals:Outbox";

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    [Range(1, 500)]
    public int BatchSize { get; init; } = 50;

    /// <summary>
    /// Upper bound for the wait between attempts while publishing keeps failing.
    /// The wait doubles from PollInterval after each failed cycle until it reaches this.
    /// </summary>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(5);
}
