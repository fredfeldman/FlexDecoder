using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Ais;

/// <summary>
/// AIS, the maritime Automatic Identification System: 9600 bit/s GMSK bursts on 161.975 MHz
/// (channel 87B, "A") and 162.025 MHz (88B, "B"), carrying ITU-R M.1371 messages: ship positions
/// (class A and B), static and voyage data, base stations, aids to navigation, SAR aircraft,
/// safety texts, AIS-SART/MOB/EPIRB alerts. The published frequency is the channel centre; the
/// channel keeps ±10 kHz around it at 48 kHz. With settings and the frequency database it brings
/// its own channels: every AIS frequency in the database (the "ais" group: both AIS channels and
/// the long-range channels 75 and 76) that a stream covers, while <see cref="AisSettings.Enabled"/> is on.
/// </summary>
public sealed class AisDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "ais";

    public string Id => ModeId;

    public string DisplayName => "AIS (ships)";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "Maritime AIS on 161.975 and 162.025 MHz: 9600 bit/s GMSK, with ship positions, names, voyage data, base stations, aids to navigation and SART alerts decoded.";

    /// <summary>Centre = published frequency; ±10 kHz at 48 kHz.</summary>
    public ChannelSpec Channel { get; } = new(0, 10_000, 48_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new AisChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Ais.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised for every message that checks on a live channel (from the decoder's thread).</summary>
    public event EventHandler<AisReception>? MessageDecoded;

    internal void Raise(AisReception reception) => MessageDecoded?.Invoke(this, reception);

    /// <summary>The message the channel list shows; its raw data is the NMEA !AIVDM form.</summary>
    public static DecodedMessage ToMessage(AisMessage message, string nmea, DateTimeOffset time, double frequencyHz, string source, double? snrDb = null) =>
        new(ModeId, time, frequencyHz, source, message.Summary, message.Fields, nmea, snrDb);
}

/// <summary>One message heard: when, on which frequency, what it says, and its NMEA form.</summary>
public sealed record AisReception(DateTimeOffset Time, double FrequencyHz, AisMessage Message, string Nmea, double? SnrDb);

internal sealed class AisChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly AisDecoderMode? _mode;
    private readonly AisReceiver _receiver;
    private readonly List<AisPacket> _packets = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;
    private int _sequence;

    public AisChannelDecoder(ChannelContext context, AisDecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new AisReceiver(context.SampleRate);
    }

    public ChannelDecoderStats Stats
    {
        get
        {
            var decoded = Interlocked.Read(ref _decoded);
            return new ChannelDecoderStats(_receiver.SnrDb, _receiver.Busy, decoded + _receiver.BadFrames, decoded);
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _packets.Clear();
        _receiver.Process(iq, _packets);
        foreach (var p in _packets)
        {
            var message = AisParser.Parse(p.Message, p.BitLength);
            if (message.Mmsi == 0)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            var at = _origin.Value + TimeSpan.FromSeconds((p.StartSample - _offset) / _context.SampleRate);
            var nmea = AisText.ToNmea(p.Message, p.BitLength, AisLink.ChannelName(_context.FrequencyHz), _sequence++);
            _context.Emit(AisDecoderMode.ToMessage(message, nmea, at, _context.FrequencyHz, _context.Source, _receiver.SnrDb));
            if (!_context.IsProbe)
            {
                _mode?.Raise(new AisReception(at, _context.FrequencyHz, message, nmea, _receiver.SnrDb));
            }
        }
    }

    public void Flush()
    {
        _receiver.Reset();
        _origin = null;
    }

    public void Dispose()
    {
    }
}
