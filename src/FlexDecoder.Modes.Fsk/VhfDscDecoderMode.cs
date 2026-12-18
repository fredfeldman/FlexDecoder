using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Fsk.Dsc;

namespace FlexDecoder.Modes.Fsk;

/// <summary>
/// VHF DSC (ITU-R M.493) on channel 70, 156.525 MHz: distress alerts, safety and routine calls
/// between ships and coast stations, 1200 Bd FSK on FM; also the ATIS identity sent on inland
/// waterways. The published frequency is the FM carrier; the channel keeps ±8 kHz at 24 kHz.
/// With settings and the frequency database it brings its own channel: every "dsc-vhf"
/// frequency in the database that a stream covers, while <see cref="DscSettings.VhfEnabled"/> is on.
/// </summary>
public sealed class VhfDscDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "dsc-vhf";

    public string Id => ModeId;

    public string DisplayName => "VHF DSC";

    public ModeCategory Category => ModeCategory.Maritime;

    public string Description => "VHF Digital Selective Calling on channel 70 (156.525 MHz): distress alerts with position, safety and routine calls, 1200 Bd FSK on FM; ATIS identities on inland waterways.";

    public ChannelSpec Channel { get; } = new(0, 8_000, 24_000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Dsc.VhfEnabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised on the channel's thread for every call heard on a live channel.</summary>
    public event EventHandler<DscReception>? CallDecoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new VhfDscChannelDecoder(this, context);

    internal void Report(ChannelContext context, DateTimeOffset time, DscCall call, double? snrDb)
    {
        var reception = new DscReception(time, context.FrequencyHz / 1e3, context.Source, call, Vhf: true, snrDb);
        context.Emit(DscDecoderMode.ToMessage(reception));
        if (!context.IsProbe)
        {
            CallDecoded?.Invoke(this, reception);
        }
    }
}

internal sealed class VhfDscChannelDecoder(VhfDscDecoderMode mode, ChannelContext context) : IChannelDecoder
{
    private readonly VhfDscReceiver _receiver = new(context.SampleRate);
    private readonly List<DscFrame> _frames = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;

    public ChannelDecoderStats Stats => new(_receiver.SnrDb, _receiver.InMessage, _receiver.Calls, Interlocked.Read(ref _decoded));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _frames.Clear();
        _receiver.Process(iq, _frames);
        Report();
    }

    public void Flush()
    {
        _frames.Clear();
        _receiver.Flush(_frames);
        Report();
        _origin = null;
    }

    private void Report()
    {
        foreach (var frame in _frames)
        {
            if (_origin is { } origin && DscParser.Parse(frame) is { } call)
            {
                Interlocked.Increment(ref _decoded);
                mode.Report(context, origin + TimeSpan.FromSeconds((frame.Sample - _offset) / context.SampleRate), call, _receiver.SnrDb);
            }
        }
    }

    public void Dispose()
    {
    }
}
