using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>
/// Morse code: every keyed carrier within 2 kHz of the channel's frequency, each read at its own
/// speed. With settings and the frequency database it brings its own channels: the CW calling and
/// beacon frequencies there, while <see cref="CwSettings.Enabled"/> is on.
/// </summary>
public sealed partial class CwDecoderMode(ISettingsService? settings = null, IFrequencyDatabase? frequencies = null) : IAutoChannelMode
{
    public const string ModeId = "cw";

    /// <summary>Carriers are looked for this far either side.</summary>
    public const double HalfWidthHz = 2000;

    public string Id => ModeId;

    public string DisplayName => "CW";

    public ModeCategory Category => ModeCategory.Amateur;

    public string Description => "Morse code (CW), 8 to 50 words per minute, by hand or by keyer: every signal within 2 kHz of the channel, read at once.";

    /// <summary>Published frequency is the carrier's own, in the middle of the channel.</summary>
    public ChannelSpec Channel { get; } = new(0, HalfWidthHz, 8000);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings?.Current.Cw.Enabled == true && frequencies is not null
            ? frequencies.AutoChannels(ModeId, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new CwChannelDecoder(context);

    /// <summary>The sending station, where the text names it: the callsign after "DE".</summary>
    internal static string? Sender(string text) =>
        SenderPattern().Matches(text) is { Count: > 0 } m ? m[^1].Groups[1].Value : null;

    [GeneratedRegex(@"(?:^|\s)DE\s+((?:[A-Z0-9]{1,3}/)?(?:[A-Z]{1,2}|[0-9][A-Z]|[A-Z][0-9])[0-9][A-Z0-9]{0,3}[A-Z](?:/[A-Z0-9]{1,4})?)(?=\s|$)")]
    private static partial Regex SenderPattern();
}

internal sealed class CwChannelDecoder : IChannelDecoder
{
    private readonly ChannelContext _context;
    private readonly CwBrowser _browser;
    private Complex[] _buffer = [];
    private DateTimeOffset? _origin;
    private long _lines;

    public CwChannelDecoder(ChannelContext context)
    {
        _context = context;
        _browser = new CwBrowser(context.SampleRate, CwDecoderMode.HalfWidthHz);
        _browser.LineDecoded += Report;
    }

    public ChannelDecoderStats Stats
    {
        get
        {
            // Carriers that have not sent Morse yet are not signals of this mode.
            var traces = _browser.Traces.ToArray().Where(t => t.EverRead).ToArray();
            var active = traces.Where(t => t.Active).ToArray();
            var lines = Interlocked.Read(ref _lines);
            return new ChannelDecoderStats(active.Length > 0 ? active.Max(t => t.SnrDb) : null, active.Length > 0, lines, lines);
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

    private void Report(CwLine line)
    {
        if (_origin is null)
        {
            return;
        }

        Interlocked.Increment(ref _lines);
        var hz = _context.FrequencyHz + line.OffsetHz;
        List<KeyValuePair<string, string>> fields =
        [
            new("Speed", line.Wpm.ToString("0 'WPM'", CultureInfo.InvariantCulture)),
            new("Frequency", (hz / 1e3).ToString("0.00 'kHz'", CultureInfo.InvariantCulture)),
            new("SNR", line.SnrDb.ToString("0 'dB in 500 Hz'", CultureInfo.InvariantCulture)),
        ];
        if (CwDecoderMode.Sender(line.Text) is { } sender)
        {
            fields.Insert(0, new("From", sender));
        }

        _context.Emit(new DecodedMessage(CwDecoderMode.ModeId, _origin.Value + TimeSpan.FromSeconds(line.StartSample / _context.SampleRate),
            hz, _context.Source, line.Text, fields, line.Text, line.SnrDb));
    }
}
