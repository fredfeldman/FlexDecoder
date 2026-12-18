namespace FlexDecoder.Signal.Tests;

/// <summary>A source that stays "Running" after its data stops must be seen as stalled.</summary>
public sealed class StallTests
{
    private sealed class ManualSource : SignalSourceBase
    {
        public override string Name => "manual";

        public override SampleKind Kind => SampleKind.Complex;

        public override Task StartAsync(CancellationToken cancellationToken = default)
        {
            SetState(SignalSourceState.Starting);
            SetTuning(48_000, 7_000_000);
            SetState(SignalSourceState.Running);
            return Task.CompletedTask;
        }

        public override Task StopAsync()
        {
            SetState(SignalSourceState.Stopped);
            return Task.CompletedTask;
        }

        public void Send() => Publish(new float[2048]);
    }

    [Fact]
    public async Task No_data_yet_is_not_a_stall()
    {
        await using var source = new ManualSource();
        await source.StartAsync();

        Assert.Null(source.Stats.LastBlockAt);
        Assert.False(source.Stats.IsStalled(DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [Fact]
    public async Task Data_that_stops_becomes_a_stall_after_a_few_seconds()
    {
        await using var source = new ManualSource();
        await source.StartAsync();
        var before = DateTimeOffset.UtcNow;
        source.Send();

        var stats = source.Stats;
        Assert.NotNull(stats.LastBlockAt);
        Assert.InRange(stats.LastBlockAt!.Value, before, DateTimeOffset.UtcNow);
        Assert.False(stats.IsStalled(stats.LastBlockAt.Value + TimeSpan.FromSeconds(2.9)));
        Assert.True(stats.IsStalled(stats.LastBlockAt.Value + SignalSourceStats.StallAfter));
    }

    [Fact]
    public async Task A_restart_forgets_the_last_block()
    {
        await using var source = new ManualSource();
        await source.StartAsync();
        source.Send();
        await source.StopAsync();
        await source.StartAsync();

        Assert.Null(source.Stats.LastBlockAt);
    }
}
