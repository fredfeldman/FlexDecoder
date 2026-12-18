using FlexDecoder.Signal;
using FlexDecoder.Signal.Flex;
using FlexDecoder.Signal.Recording;

namespace FlexDecoder.Services;

/// <summary>One running signal source with what consumes it: fan-out, decoder attachment, optional recorder.</summary>
public sealed class ReceiverStream
{
    internal ReceiverStream(int id, ISignalSource source)
    {
        Id = id;
        Source = source;
    }

    public int Id { get; }

    public ISignalSource Source { get; }

    public string Name => Source.Name;

    /// <summary>Hand-off point for consumers (decoders, spectrum, recorder).</summary>
    public SampleFanOut FanOut { get; } = new();

    internal CancellationTokenSource? PumpCts { get; set; }

    internal Task? Pump { get; set; }

    internal IAsyncDisposable? DecoderAttachment { get; set; }

    internal readonly Lock RecorderLock = new();

    internal IqRecorder? RecorderField;

    internal IDisposable? RecorderSubscription { get; set; }

    public IqRecorder? Recorder
    {
        get
        {
            lock (RecorderLock)
            {
                return RecorderField;
            }
        }
    }

    /// <summary>Whether the app can move this stream's frequency (a FlexRadio pan or slice, an Airspy).</summary>
    public bool CanRetune => Source is ITunableSource { CanRetune: true };
}
