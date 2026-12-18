using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Ale;

/// <summary>
/// One ALE channel inside a wideband I/Q stream: extracts it, decodes words and assembles
/// calls. Feed wideband blocks; read back the words and finished calls.
/// </summary>
public sealed class AleChannelReceiver
{
    /// <summary>Channel rate aimed for: 8 kHz gives exactly 64 samples per 8 ms tone.</summary>
    public const double PreferredChannelRate = 8_000;

    /// <summary>Lowest and highest channel rates accepted when the input rate cannot give 8 kHz.</summary>
    public const double MinChannelRate = 6_000;

    public const double MaxChannelRate = 16_000;

    /// <summary>Passband kept either side of the band centre: tones span ±875 Hz, plus keying sidebands.</summary>
    public const double PassbandHalfWidthHz = 1_100;

    private readonly ChannelExtractor _extractor;
    private readonly AleBasebandReceiver _baseband;

    /// <param name="channelDialHz">ALE channel's USB dial frequency, Hz.</param>
    /// <exception cref="NotSupportedException">No usable channel rate can be reached from <paramref name="inputRate"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The channel is not inside the input stream.</exception>
    public AleChannelReceiver(double inputRate, double inputCenterHz, double channelDialHz)
    {
        _extractor = new ChannelExtractor(inputRate, inputCenterHz, channelDialHz,
            AleSignal.BandCentreHz, PassbandHalfWidthHz, ChooseChannelRate(inputRate));
        _baseband = new AleBasebandReceiver(_extractor.OutputRate);
    }

    public double ChannelDialHz => _extractor.ChannelDialHz;

    public double OutputRate => _extractor.OutputRate;

    /// <summary>
    /// The channel rate to decimate <paramref name="inputRate"/> to: an integer fraction of it
    /// that is a whole number of kHz (so an 8 ms tone is a whole number of samples, divisible by
    /// the decoder's 8 timing phases), as close to 8 kHz as possible.
    /// </summary>
    /// <exception cref="NotSupportedException">No such rate exists between 6 and 16 kHz.</exception>
    public static double ChooseChannelRate(double inputRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputRate);

        double? best = null;
        for (var decimation = Math.Max(1, (int)Math.Floor(inputRate / MaxChannelRate));
             decimation <= (int)Math.Ceiling(inputRate / MinChannelRate);
             decimation++)
        {
            var rate = inputRate / decimation;
            if (IsUsableChannelRate(rate)
                && (best is null || Math.Abs(rate - PreferredChannelRate) < Math.Abs(best.Value - PreferredChannelRate)))
            {
                best = rate;
            }
        }

        return best ?? throw new NotSupportedException(
            $"ALE cannot be decoded from a {inputRate:0.###} Hz stream: it does not divide down to a whole number of kHz between {MinChannelRate / 1e3:0} and {MaxChannelRate / 1e3:0} kHz.");
    }

    /// <summary>Whether the decoder can work at <paramref name="rate"/>: a whole number of kHz from 6 to 16.</summary>
    public static bool IsUsableChannelRate(double rate)
    {
        var khz = rate / 1e3;
        return rate is >= MinChannelRate and <= MaxChannelRate && Math.Abs(khz - Math.Round(khz)) < 1e-9;
    }

    /// <summary>Processes wideband interleaved I/Q.</summary>
    public (IReadOnlyList<AleWord> Words, IReadOnlyList<AleCall> Calls) Process(ReadOnlySpan<float> wideband) =>
        _baseband.Process(_extractor.Process(wideband));

    /// <summary>Ends the input: returns remaining words and the last call.</summary>
    public (IReadOnlyList<AleWord> Words, IReadOnlyList<AleCall> Calls) Flush() => _baseband.Flush();
}

/// <summary>
/// Decodes words and assembles calls from one ALE channel already cut out of the stream:
/// baseband I/Q with the tone band centred on 0 Hz, at a whole number of kHz from 6 to 16.
/// Call times are offsets from the first sample given.
/// </summary>
public sealed class AleBasebandReceiver
{
    private readonly AleDecoder _decoder;
    private readonly AleCallAssembler _assembler;

    /// <exception cref="NotSupportedException"><paramref name="sampleRate"/> is not a usable channel rate.</exception>
    public AleBasebandReceiver(double sampleRate)
    {
        if (!AleChannelReceiver.IsUsableChannelRate(sampleRate))
        {
            throw new NotSupportedException(
                $"ALE needs a channel rate of a whole number of kHz from {AleChannelReceiver.MinChannelRate / 1e3:0} to {AleChannelReceiver.MaxChannelRate / 1e3:0}; got {sampleRate:0.###} Hz.");
        }

        _decoder = new AleDecoder(sampleRate);
        _assembler = new AleCallAssembler(sampleRate);
    }

    public double SampleRate => _decoder.SampleRate;

    /// <summary>Processes baseband interleaved I/Q.</summary>
    public (IReadOnlyList<AleWord> Words, IReadOnlyList<AleCall> Calls) Process(ReadOnlySpan<float> iq)
    {
        var words = _decoder.Process(iq);
        return (words, Assemble(words, flush: false));
    }

    /// <summary>Ends the input: returns remaining words and the last call.</summary>
    public (IReadOnlyList<AleWord> Words, IReadOnlyList<AleCall> Calls) Flush()
    {
        var words = _decoder.Flush();
        return (words, Assemble(words, flush: true));
    }

    private List<AleCall> Assemble(IReadOnlyList<AleWord> words, bool flush)
    {
        var calls = new List<AleCall>();
        foreach (var word in words)
        {
            if (_assembler.Add(word) is { } call)
            {
                calls.Add(call);
            }
        }

        if ((flush ? _assembler.Flush() : _assembler.Tick(_decoder.SamplesProcessed)) is { } last)
        {
            calls.Add(last);
        }

        return calls;
    }
}
