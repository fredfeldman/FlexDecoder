using System.Globalization;
using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Psk;

/// <summary>
/// BPSK31/63/125 on the amateur PSK watch frequencies in the frequency database. Each channel is
/// a USB dial frequency and covers the 3 kHz above it, where every PSK trace is decoded at once.
/// </summary>
public sealed class PskDecoderMode(ISettingsService settings, IFrequencyDatabase frequencies) : IAutoChannelMode
{
    public const string ModeId = "psk";

    /// <summary>The passband centre, 1500 Hz above the dial: audio 0–3000 Hz.</summary>
    public const double AudioCentreHz = 1500;

    public string Id => ModeId;

    public string DisplayName => "PSK";

    public ModeCategory Category => ModeCategory.Amateur;

    public string Description => "Amateur keyboard modes BPSK31, 63 and 125 and their QPSK forms (Varicode): every trace in the 3 kHz above a USB dial frequency, decoded at once.";

    /// <summary>Published frequency is the USB dial; the channel is audio 0–3000 Hz.</summary>
    public ChannelSpec Channel { get; } = new(AudioCentreHz, 1500, 8000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Psk.Enabled
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new PskChannelDecoder(context);

    public static string SpeedName(double baud, bool qpsk = false) => (qpsk ? "Q" : "") + baud switch
    {
        31.25 => "PSK31",
        62.5 => "PSK63",
        125 => "PSK125",
        _ => $"PSK {baud:0.##} Bd",
    };
}

internal sealed class PskChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly PskBrowser _browser;
    private Complex[] _buffer = [];
    private DateTimeOffset? _origin;
    private long _lines;

    public PskChannelDecoder(ChannelContext context)
    {
        _context = context;
        _browser = new PskBrowser(context.SampleRate, PskDecoderMode.AudioCentreHz);
        _browser.LineDecoded += Report;
    }

    public ChannelDecoderStats Stats
    {
        get
        {
            var traces = _browser.Traces.ToArray();
            var locked = traces.Where(t => t.Locked).ToArray();
            return new ChannelDecoderStats(locked.Length > 0 ? locked.Max(t => t.SnrDb) : null, locked.Length > 0, traces.Count(t => t.EverLocked) + Interlocked.Read(ref _lines), Interlocked.Read(ref _lines));
        }
    }

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        _origin ??= time;
        var n = iq.Length / 2;
        if (_buffer.Length < n)
        {
            _buffer = new Complex[n];
        }

        for (var i = 0; i < n; i++)
        {
            _buffer[i] = new Complex(iq[2 * i], iq[(2 * i) + 1]);
        }

        _browser.Process(_buffer.AsSpan(0, n));
    }

    public void Flush()
    {
        _browser.Flush();
        _origin = null;
    }

    public void Dispose()
    {
    }

    private void Report(PskLine line)
    {
        if (_origin is null)
        {
            return;
        }

        Interlocked.Increment(ref _lines);
        var audioHz = PskDecoderMode.AudioCentreHz + line.OffsetHz;
        var rfHz = _context.FrequencyHz + audioHz;
        KeyValuePair<string, string>[] fields =
        [
            new("Mode", PskDecoderMode.SpeedName(line.Baud, line.Qpsk)),
            new("Frequency", (rfHz / 1e3).ToString("0.000 'kHz'", CultureInfo.InvariantCulture)),
            new("Audio", audioHz.ToString("0 'Hz'", CultureInfo.InvariantCulture)),
            new("SNR", line.SnrDb.ToString("0 'dB'", CultureInfo.InvariantCulture) + $" in {line.Baud:0.##} Hz"),
        ];
        _context.Emit(new DecodedMessage(PskDecoderMode.ModeId, _origin.Value + TimeSpan.FromSeconds(line.StartSample / _context.SampleRate),
            rfHz, _context.Source, line.Text, fields, line.Text, line.SnrDb));
    }
}
