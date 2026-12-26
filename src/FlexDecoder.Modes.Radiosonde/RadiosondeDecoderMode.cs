using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Radiosonde;

/// <summary>
/// Weather balloons' radiosondes of the type Vaisala RS41: GFSK at 4800 bit/s, one frame a second
/// with the position, and the temperature, humidity and (RS41-SGP) pressure around it. They may
/// be on any frequency from 400 to 406 MHz, so this mode's channels search 200 kHz each.
/// Its channels need a stream as wide: <see cref="RadiosondeChannelMode"/> is for narrower ones.
/// </summary>
public sealed class RadiosondeDecoderMode(ISettingsService? settings = null) : IAutoChannelMode
{
    public const string ModeId = "rs41";

    private const double SpacingHz = 200_000;

    /// <summary>
    /// Sondes are set to multiples of 10 kHz, so the channels meet 5 kHz off them: none lies in
    /// two channels.
    /// </summary>
    private static readonly double[] Band = [.. Enumerable.Range(0, 30).Select(i => 400_095_000 + (i * SpacingHz))];

    private readonly SondeLog _log = new();

    public string Id => ModeId;

    public string DisplayName => "RS41 radiosondes";

    public ModeCategory Category => ModeCategory.Weather;

    public string Description => "Weather balloons' Vaisala RS41 radiosondes, 400 to 406 MHz: every one within 100 kHz of the channel's frequency, with position, altitude, wind, temperature, humidity and pressure.";

    public ChannelSpec Channel { get; } = new(0, (SpacingHz / 2) + 6_000, 300_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new RadiosondeChannelDecoder(context, SpacingHz / 2, _log, Raise);

    public IReadOnlyList<double> AutoChannelFrequencies => settings?.Current.Radiosonde.Enabled == true ? Band : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Call after the switch changes, so the engine takes up or drops the channels.</summary>
    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Raised for every frame read on a live channel (from the decoder's thread).</summary>
    public event EventHandler<SondeReport>? FrameDecoded;

    private void Raise(SondeReport report) => FrameDecoded?.Invoke(this, report);
}

/// <summary>The same on one known frequency, for streams and recordings too narrow to search.</summary>
public sealed class RadiosondeChannelMode : IDecoderMode
{
    public const string ModeId = "rs41-channel";

    private readonly SondeLog _log = new();

    public string Id => ModeId;

    public string DisplayName => "RS41 radiosonde (one frequency)";

    public ModeCategory Category => ModeCategory.Weather;

    public string Description => "A Vaisala RS41 radiosonde within 6 kHz of the channel's frequency, for a stream or recording narrower than 200 kHz.";

    public ChannelSpec Channel { get; } = new(0, 11_000, 48_000);

    public IChannelDecoder CreateDecoder(ChannelContext context) =>
        new RadiosondeChannelDecoder(context, 6_000, _log, r => FrameDecoded?.Invoke(this, r));

    /// <summary>Raised for every frame read on a live channel (from the decoder's thread).</summary>
    public event EventHandler<SondeReport>? FrameDecoded;
}

internal sealed class RadiosondeChannelDecoder(ChannelContext context, double halfWidthHz, SondeLog log, Action<SondeReport> raise) : IChannelDecoder
{
    // A trial decode must not leave traces.
    private readonly SondeLog _log = context.IsProbe ? new SondeLog() : log;
    private readonly SondeReceiver _receiver = new(context.SampleRate, halfWidthHz);
    private readonly List<SondeFrame> _frames = [];
    private DateTimeOffset? _origin;
    private long _offset;
    private long _decoded;
    private double? _snr;

    public ChannelDecoderStats Stats
    {
        get
        {
            var decoded = Interlocked.Read(ref _decoded);
            return new ChannelDecoderStats(_snr, _receiver.Signals > 0, Math.Max(decoded, _receiver.Found), decoded);
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _offset = _receiver.Samples;
        }

        _receiver.Process(iq, _frames);
        Report();
    }

    public void Flush()
    {
        _receiver.Flush(_frames);
        Report();
        _origin = null;
    }

    public void Dispose()
    {
    }

    private void Report()
    {
        foreach (var f in _frames)
        {
            if (Rs41Telemetry.Parse(f.Blocks) is not { } telemetry)
            {
                continue;
            }

            Interlocked.Increment(ref _decoded);
            _snr = f.SnrDb;
            var at = (_origin ?? DateTimeOffset.UtcNow) + TimeSpan.FromSeconds((f.StartSample - _offset) / context.SampleRate);
            if (_log.Add(at, context.FrequencyHz + f.OffsetHz, telemetry, f.CorrectedBytes, f.SnrDb) is not { } report)
            {
                continue;
            }

            if (report.IsNews)
            {
                context.Emit(ToMessage(report, context.Source));
            }

            if (!context.IsProbe)
            {
                raise(report);
            }
        }

        _frames.Clear();
    }

    private static DecodedMessage ToMessage(SondeReport r, string source) =>
        new(RadiosondeDecoderMode.ModeId, r.Time, r.FrequencyHz, source, r.Summary, r.Fields, null, r.SnrDb);
}
