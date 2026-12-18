using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Aprs;

/// <summary>
/// APRS and other AX.25 packet on VHF: 1200 bit/s Bell 202 AFSK over narrowband FM, as on
/// 144.390 MHz in North America. The published frequency is the FM carrier; the channel keeps
/// ±8 kHz around it, enough for 3–5 kHz deviation, the 2200 Hz tone and a kilohertz or two of
/// tuning error. With settings and the frequency database it brings its own channels: every
/// APRS frequency in the database (the "aprs" group and any bookmark of that mode) that a stream
/// covers, while <see cref="AprsSettings.Enabled"/> is on.
/// </summary>
/// <param name="settings">For the on/off switch; without it the mode brings no channels.</param>
/// <param name="frequencies">Where the APRS frequencies come from; without it the mode brings no channels.</param>
public sealed class AprsDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "aprs";

    /// <summary>The North American APRS frequency (Wikipedia, "Automatic Packet Reporting System").</summary>
    public const double NorthAmericaHz = 144_390_000;

    public string Id => ModeId;

    public string DisplayName => "APRS / AX.25 (VHF)";

    public ModeCategory Category => ModeCategory.Amateur;

    public string Description => "Amateur packet radio on VHF FM: AX.25 at 1200 bit/s (Bell 202 AFSK), with APRS positions, Mic-E, weather, objects, messages and status decoded (144.390 MHz in North America).";

    /// <summary>Carrier = published frequency; ±8 kHz at 24 kHz or more.</summary>
    public ChannelSpec Channel { get; } = new(0, 8_000, 24_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new AprsChannelDecoder(context, this);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Aprs.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised for every frame that checks, with its APRS reading (from the decoder's thread).</summary>
    public event EventHandler<AprsReception>? PacketDecoded;

    internal void Raise(AprsReception reception) => PacketDecoded?.Invoke(this, reception);

    /// <summary>The message the channel list shows for a decoded frame.</summary>
    public static DecodedMessage ToMessage(Ax25Frame frame, AprsPacket packet, DateTimeOffset time, double frequencyHz, string source)
    {
        var fields = new List<KeyValuePair<string, string>>(packet.Fields.Count + 1) { new("Type", packet.Type) };
        fields.AddRange(packet.Fields);
        return new DecodedMessage(ModeId, time, frequencyHz, source, packet.Summary, fields, frame.ToMonitorString());
    }
}

/// <summary>One frame heard: when, where, the frame and what it says.</summary>
public sealed record AprsReception(DateTimeOffset Time, double FrequencyHz, Ax25Frame Frame, AprsPacket Packet);

internal sealed class AprsChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly AprsDecoderMode? _mode;
    private readonly AfskReceiver _receiver;
    private readonly List<HdlcFrame> _frames = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public AprsChannelDecoder(ChannelContext context, AprsDecoderMode? mode = null)
    {
        _context = context;
        _mode = mode;
        _receiver = new AfskReceiver(context.SampleRate);
    }

    public ChannelDecoderStats Stats
    {
        get
        {
            var decoded = Interlocked.Read(ref _decoded);
            // Found: every packet heard, decoded or not (a packet several slicers got counts once).
            return new ChannelDecoderStats(null, _receiver.Busy, decoded + _receiver.FailedFrames, decoded);
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _frames.Clear();
        _receiver.Process(iq, _frames);
        foreach (var f in _frames)
        {
            if (Ax25Frame.TryParse(f.Octets) is not { } frame)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            var at = _origin.Value + TimeSpan.FromSeconds((f.StartSample - _offset) / _context.SampleRate);
            var packet = AprsParser.Parse(frame);
            _context.Emit(AprsDecoderMode.ToMessage(frame, packet, at, _context.FrequencyHz, _context.Source));
            if (!_context.IsProbe)
            {
                _mode?.Raise(new AprsReception(at, _context.FrequencyHz, frame, packet));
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
