namespace FlexDecoder.Signal.Tests;

public sealed class StreamClockTests
{
    private const double Rate = 48_000;
    private const int Pairs = 480; // 10 ms blocks

    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static SampleBlock Block(DateTimeOffset receivedAt, double rate = Rate) =>
        new(new float[Pairs * 2], SampleKind.Complex, rate, 14_100_000, receivedAt);

    /// <summary>Arrival time of block <paramref name="n"/> (counted from 0) of a steady stream that began at <see cref="T0"/>.</summary>
    private static DateTimeOffset Arrival(int n, double clockRatio = 1) =>
        T0 + TimeSpan.FromSeconds((n + 1) * Pairs / Rate * clockRatio);

    [Fact]
    public void First_block_sets_the_origin_at_its_first_sample()
    {
        var clock = new StreamClock();

        Assert.True(clock.Follows(Block(Arrival(0))));
        clock.Add(Block(Arrival(0)));

        Assert.Equal(T0, clock.Origin);
        Assert.Equal(T0 + TimeSpan.FromSeconds(1), clock.TimeOf(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_steady_stream_with_jitter_follows_on()
    {
        var clock = new StreamClock();
        var random = new Random(1);
        for (var n = 0; n < 1000; n++)
        {
            var block = Block(Arrival(n) + TimeSpan.FromMilliseconds(random.Next(0, 40)));
            Assert.True(clock.Follows(block));
            clock.Add(block);
        }

        Assert.Equal(1000L * Pairs, clock.Samples);
        Assert.InRange((clock.Origin!.Value - T0).TotalMilliseconds, 0, 40);
    }

    [Fact]
    public void A_restart_or_lost_samples_break_the_stream()
    {
        var clock = new StreamClock();
        for (var n = 0; n < 100; n++)
        {
            clock.Add(Block(Arrival(n)));
        }

        // Receiver stopped for a minute and started again with the same tuning.
        Assert.False(clock.Follows(Block(Arrival(100) + TimeSpan.FromMinutes(1))));

        // Another sample rate.
        Assert.False(clock.Follows(Block(Arrival(100), rate: 96_000)));

        Assert.True(clock.Follows(Block(Arrival(100))));
    }

    [Fact]
    public void Clock_drift_is_followed_rather_than_breaking_the_stream()
    {
        // The radio's sample clock runs 100 ppm slow against the PC: after an hour that is 0.36 s.
        var clock = new StreamClock(TimeSpan.FromSeconds(0.2));
        const int blocks = 360_000;
        for (var n = 0; n < blocks; n++)
        {
            var block = Block(Arrival(n, 1.0001));
            Assert.True(clock.Follows(block));
            clock.Add(block);
        }

        var lastSample = clock.TimeOf(TimeSpan.FromSeconds(clock.Samples / Rate));
        Assert.InRange((lastSample - Arrival(blocks - 1, 1.0001)).TotalMilliseconds, -50, 50);
    }

    [Fact]
    public void Reset_starts_again_from_the_next_block()
    {
        var clock = new StreamClock();
        clock.Add(Block(Arrival(0)));
        clock.Reset();

        Assert.Null(clock.Origin);
        var later = T0 + TimeSpan.FromHours(1);
        clock.Add(Block(later));
        Assert.Equal(later - TimeSpan.FromSeconds(Pairs / Rate), clock.Origin);
    }
}
