using Bank.Withdrawals.Events;

namespace Bank.Withdrawals.Tests;

public sealed class OutboxBackoffTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Max = TimeSpan.FromMinutes(5);

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Uses_the_poll_interval_while_healthy(int failures)
    {
        Assert.Equal(Poll, OutboxBackoff.NextDelay(failures, Poll, Max, random: 0.5));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    public void Doubles_the_wait_after_each_failure(int failures, int expectedSeconds)
    {
        // random = 1 gives the full (un-jittered) delay.
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), OutboxBackoff.NextDelay(failures, Poll, Max, random: 1));
    }

    [Fact]
    public void Never_waits_longer_than_the_cap()
    {
        Assert.Equal(Max, OutboxBackoff.NextDelay(1_000, Poll, Max, random: 1));
    }

    [Fact]
    public void Jitter_keeps_the_wait_between_half_and_full()
    {
        Assert.Equal(TimeSpan.FromSeconds(4), OutboxBackoff.NextDelay(3, Poll, Max, random: 0));
        Assert.Equal(TimeSpan.FromSeconds(6), OutboxBackoff.NextDelay(3, Poll, Max, random: 0.5));
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(5.0)]
    public void Out_of_range_random_values_are_clamped(double random)
    {
        var delay = OutboxBackoff.NextDelay(3, Poll, Max, random);

        Assert.InRange(delay, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8));
    }
}
