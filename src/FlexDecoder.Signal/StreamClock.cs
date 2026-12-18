namespace FlexDecoder.Signal;

/// <summary>
/// Turns sample positions in a stream into clock time, and notices when the stream breaks.
/// The clock is anchored on the first block's arrival time and then advanced by counting
/// samples, nudged slowly towards the blocks' arrival times so clock drift cannot build up.
/// A block that arrives far from where the count puts it (the source was stopped and started,
/// another recording was played, or samples were lost) does not follow on from the stream.
/// </summary>
/// <param name="tolerance">How far a block's arrival may be from the count before it is a break.</param>
public sealed class StreamClock(TimeSpan tolerance)
{
    /// <summary>Share of each block's timing error taken into the clock: about a second to settle at 100 blocks/s.</summary>
    private const double Gain = 0.01;

    private double _rate;
    private long _samples;

    public StreamClock()
        : this(TimeSpan.FromSeconds(1))
    {
    }

    /// <summary>Clock time of the stream's first sample, or null before the first block.</summary>
    public DateTimeOffset? Origin { get; private set; }

    /// <summary>Samples (pairs, for I/Q) counted since <see cref="Origin"/>.</summary>
    public long Samples => _samples;

    /// <summary>Clock time of sample <paramref name="offset"/> after the origin.</summary>
    public DateTimeOffset TimeOf(TimeSpan offset) =>
        (Origin ?? throw new InvalidOperationException("The clock has not been started.")) + offset;

    /// <summary>Whether <paramref name="block"/> carries on from the blocks already added (always true before the first).</summary>
    public bool Follows(SampleBlock block) =>
        Origin is null || (block.SampleRate == _rate && Error(block).Duration() <= tolerance);

    /// <summary>Counts <paramref name="block"/>; the first block after <see cref="Reset"/> sets the origin.</summary>
    public void Add(SampleBlock block)
    {
        if (Origin is null)
        {
            _rate = block.SampleRate;
            _samples = block.SampleCount;
            Origin = block.ReceivedAt - TimeSpan.FromSeconds(block.SampleCount / block.SampleRate);
            return;
        }

        var error = Error(block);
        _samples += block.SampleCount;
        Origin += error * Gain;
    }

    /// <summary>Forgets the stream; the next block starts it again.</summary>
    public void Reset()
    {
        Origin = null;
        _samples = 0;
        _rate = 0;
    }

    /// <summary>How much later the block arrived than the count says its last sample was.</summary>
    private TimeSpan Error(SampleBlock block) =>
        block.ReceivedAt - (Origin!.Value + TimeSpan.FromSeconds((_samples + block.SampleCount) / _rate));
}
