using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Beacon406;

/// <summary>
/// 406 MHz distress beacons of the Cospas-Sarsat system, first generation (C/S T.001): EPIRBs on
/// ships, ELTs in aircraft and personal locator beacons, sending half a second of 400 bit/s
/// biphase-L phase modulation about every 50 s. They use several channels between 406.0 and
/// 406.1 MHz and drift by up to 5 kHz, so each channel of this mode takes 32 kHz and every beacon
/// in it is read, reported at the frequency it was heard on. Second-generation beacons
/// (C/S T.018, spread spectrum) are not decoded.
/// </summary>
public sealed class Beacon406DecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "beacon406";

    /// <summary>Beacons are looked for this far either side of the channel's frequency.</summary>
    public const double HalfWidthHz = 16_000;

    public string Id => ModeId;

    public string DisplayName => "406 MHz beacons";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "Cospas-Sarsat distress beacons (EPIRB, ELT, PLB) between 406.0 and 406.1 MHz, first generation, 400 bit/s: identity, country, position, and whether it is an alert or a test.";

    /// <summary>Room for a beacon's own bandwidth beyond the frequencies searched.</summary>
    public ChannelSpec Channel { get; } = new(0, HalfWidthHz + 1_500, 48_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new Beacon406ChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Beacon406.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised for every message read on a live channel (from the decoder's thread).</summary>
    public event EventHandler<BeaconReception>? MessageDecoded;

    internal void Raise(BeaconReception reception) => MessageDecoded?.Invoke(this, reception);

    internal static DecodedMessage ToMessage(BeaconReception r, string source)
    {
        List<KeyValuePair<string, string>> fields =
        [
            .. r.Message.Fields,
            new("Frequency", (r.FrequencyHz / 1e6).ToString("0.0000 'MHz'", CultureInfo.InvariantCulture)),
            new("Bits corrected", r.CorrectedBits.ToString(CultureInfo.InvariantCulture)),
        ];
        return new DecodedMessage(ModeId, r.Time, r.FrequencyHz, source, r.Message.Summary, fields, r.Message.Hex, r.SnrDb);
    }
}

/// <summary>One transmission of a beacon: when, on which frequency, and what it said.</summary>
/// <param name="SnrDb">In 3 kHz.</param>
public sealed record BeaconReception(DateTimeOffset Time, double FrequencyHz, BeaconMessage Message, int CorrectedBits, double SnrDb);

internal sealed class Beacon406ChannelDecoder(ChannelContext context, Beacon406DecoderMode? mode) : IChannelDecoder
{
    private readonly BeaconReceiver _receiver = new(context.SampleRate, Beacon406DecoderMode.HalfWidthHz);
    private readonly List<BeaconBurst> _bursts = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;
    private double? _snr;

    public ChannelDecoderStats Stats
    {
        get
        {
            var decoded = Interlocked.Read(ref _decoded);
            return new ChannelDecoderStats(_snr, _receiver.Busy, Math.Max(decoded, _receiver.Found), decoded);
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _receiver.Process(iq, _bursts);
        Report();
    }

    public void Flush()
    {
        _receiver.Flush(_bursts);
        Report();
        _origin = null;
    }

    public void Dispose()
    {
    }

    private void Report()
    {
        foreach (var b in _bursts)
        {
            var at = (_origin ?? DateTimeOffset.UtcNow) + TimeSpan.FromSeconds((b.StartSample - _offset) / context.SampleRate);
            var reception = new BeaconReception(at, context.FrequencyHz + b.OffsetHz, BeaconParser.Parse(b.Bits, b.SecondFieldValid), b.CorrectedBits, b.SnrDb);
            Interlocked.Increment(ref _decoded);
            _snr = b.SnrDb;
            context.Emit(Beacon406DecoderMode.ToMessage(reception, context.Source));
            if (!context.IsProbe)
            {
                mode?.Raise(reception);
            }
        }

        _bursts.Clear();
    }
}
