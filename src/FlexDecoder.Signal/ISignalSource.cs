using System.Threading.Channels;

namespace FlexDecoder.Signal;

public enum SignalSourceState
{
    Stopped,
    Starting,
    Running,
    Stopping,
    Faulted,
}

/// <summary>Running counters a source keeps while it runs.</summary>
/// <param name="LastBlockAt">When the latest block arrived; null before the first.</param>
public sealed record SignalSourceStats(
    long Blocks,
    long Samples,
    long DroppedBlocks,
    long LostPackets,
    double MeasuredSampleRate,
    double LevelDbfs,
    DateTimeOffset? LastBlockAt = null)
{
    /// <summary>
    /// A running source that has sent nothing for this long has stalled: a radio sends
    /// several blocks a second. Its rate and level are then out of date.
    /// </summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(3);

    /// <summary>Data arrived once but has not for <see cref="StallAfter"/> (the pan was closed, the network dropped…).</summary>
    public bool IsStalled(DateTimeOffset now) => LastBlockAt is { } last && now - last >= StallAfter;
}

/// <summary>
/// Anything that produces samples for the decoder: a sound card, a FlexRadio DAX IQ stream,
/// an SDR, a file. The DSP chain reads <see cref="Samples"/> and does not care which.
/// </summary>
public interface ISignalSource : IAsyncDisposable
{
    string Name { get; }

    SignalSourceState State { get; }

    /// <summary>Human-readable detail for the current state, e.g. the error when faulted.</summary>
    string? StatusMessage { get; }

    SampleKind Kind { get; }

    /// <summary>Samples (or I/Q pairs) per second; 0 until known.</summary>
    double SampleRate { get; }

    /// <summary>I/Q centre frequency, or the USB dial frequency for audio; 0 until known.</summary>
    double CenterFrequencyHz { get; }

    SignalSourceStats Stats { get; }

    /// <summary>Raised on any change to <see cref="State"/>, rate, frequency or status message.</summary>
    event EventHandler? StateChanged;

    /// <summary>Sample blocks, in order. Bounded: when the reader falls behind, the oldest blocks are dropped and counted.</summary>
    ChannelReader<SampleBlock> Samples { get; }

    Task StartAsync(CancellationToken cancellationToken = default);

    Task StopAsync();
}
