namespace FlexDecoder.Core.Decoding;

/// <summary>
/// A signal type the app can decode. One instance per mode, registered in DI; the decoder
/// engine asks it for a decoder for each channel that uses it.
/// </summary>
public interface IDecoderMode
{
    /// <summary>Short stable identifier, stored in settings and messages, e.g. "hfdl".</summary>
    string Id { get; }

    string DisplayName { get; }

    ModeCategory Category { get; }

    /// <summary>One line on what the mode is, for pickers.</summary>
    string Description { get; }

    ChannelSpec Channel { get; }

    /// <summary>Creates the decoder for one channel. Called again when the stream's rate or tuning changes.</summary>
    IChannelDecoder CreateDecoder(ChannelContext context);

    /// <summary>
    /// What the mode's signals look like, for the signal identifier. A signature with the same
    /// <see cref="SignalSignature.Id"/> replaces the bundled one.
    /// </summary>
    IReadOnlyList<SignalSignature> Signatures => [];

    /// <summary>
    /// How long a capture a trial decode needs to be sure of holding something to decode, s:
    /// for a mode sent in UTC slots, a slot and most of a transmission, however the capture falls
    /// (FT8 26 s). 0 when a few seconds of any signal will do.
    /// </summary>
    double ProbeSeconds => 0;
}

/// <summary>What a channel decoder is told about its channel.</summary>
/// <param name="FrequencyHz">Published frequency of the channel.</param>
/// <param name="SampleRate">Rate of the baseband it will be given (complex pairs per second), centred on the signal.</param>
/// <param name="Source">Name of the stream, for <see cref="DecodeEvent.Source"/>.</param>
/// <param name="Emit">Reports an event. May be called from the decoder's own thread.</param>
/// <param name="IsProbe">
/// A trial decode by the signal identifier on a few seconds of captured samples: report events
/// through <paramref name="Emit"/> as usual, but keep nothing (no files, no shared state, no live
/// channel lists).
/// </param>
public sealed record ChannelContext(double FrequencyHz, double SampleRate, string Source, Action<DecodeEvent> Emit, bool IsProbe = false);

/// <summary>Decodes one channel. Calls come from a single worker thread, in order.</summary>
public interface IChannelDecoder : IDisposable
{
    /// <summary>
    /// Processes baseband I/Q (interleaved I, Q floats, centred on the signal, at
    /// <see cref="ChannelContext.SampleRate"/>) whose first sample was received at <paramref name="time"/>.
    /// Between flushes the samples are continuous and the times follow the sample count exactly,
    /// so a decoder may time anything by counting samples from the first block.
    /// </summary>
    void Process(ReadOnlySpan<float> iq, DateTimeOffset time);

    /// <summary>
    /// The input has ended or broken (stream stopped or gone quiet, samples lost, retuned):
    /// finish whatever is in progress with the samples already given. The next
    /// <see cref="Process"/> call starts a fresh, unrelated run of samples.
    /// </summary>
    void Flush()
    {
    }

    /// <summary>Counters and measurements for the channel list.</summary>
    ChannelDecoderStats Stats { get; }
}

/// <summary>A decoder's view of how its channel is going.</summary>
/// <param name="SnrDb">Latest signal-to-noise estimate in the channel, dB, if it measures one.</param>
/// <param name="Synced">Locked onto a signal right now.</param>
/// <param name="Found">Signals (bursts, transmissions) found.</param>
/// <param name="Decoded">Of those, decoded successfully.</param>
public sealed record ChannelDecoderStats(double? SnrDb, bool Synced, long Found, long Decoded)
{
    public static ChannelDecoderStats Empty { get; } = new(null, false, 0, 0);
}

/// <summary>
/// A mode that brings its own channels, decoded wherever a stream covers them without the user
/// adding each one (HFDL: every ground-station frequency; ALE: the scan list).
/// </summary>
public interface IAutoChannelMode : IDecoderMode
{
    /// <summary>Published frequencies to decode now, Hz; empty when the mode is switched off.</summary>
    IReadOnlyList<double> AutoChannelFrequencies { get; }

    /// <summary>Raised when <see cref="AutoChannelFrequencies"/> changes.</summary>
    event EventHandler? AutoChannelsChanged;

    /// <summary>Settings that choose the channels changed: raises <see cref="AutoChannelsChanged"/>.</summary>
    void ReloadChannels();
}
