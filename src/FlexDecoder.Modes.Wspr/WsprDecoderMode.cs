using System.Globalization;
using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Wspr;

/// <summary>A WSPR decode with where and when it was heard.</summary>
/// <param name="Slot">UTC start of the even minute.</param>
/// <param name="FrequencyHz">RF frequency of the signal centre.</param>
/// <param name="AudioHz">Signal centre above the dial.</param>
/// <param name="DtSeconds">Start time error against one second into the slot (a station's clock).</param>
public sealed record WsprReception(DateTimeOffset Slot, double FrequencyHz, double AudioHz, double DtSeconds, double DriftHzPerMinute, double SnrDb, WsprMessage Message, string Source);

/// <summary>
/// WSPR on the WSPR frequencies in the frequency database: the 200 Hz above 1400 Hz over each
/// USB dial frequency, decoded at the end of each two-minute slot. Transmissions start one
/// second into an even UTC minute and last 110.6 s (K1JT and W1BW, "WSPRing Around the World",
/// QST, November 2010).
/// </summary>
public sealed class WsprDecoderMode(ISettingsService settings, IFrequencyDatabase frequencies) : IAutoChannelMode
{
    public const string ModeId = "wspr";

    /// <summary>The passband centre, 1500 Hz above the dial: audio 1400–1600 Hz, with margin.</summary>
    public const double AudioCentreHz = 1500;

    public const double SlotSeconds = 120;

    /// <summary>Nominal transmission start after the even minute.</summary>
    public const double StartSeconds = 1;

    public string Id => ModeId;

    public string DisplayName => "WSPR";

    public ModeCategory Category => ModeCategory.Amateur;

    public string Description => "Amateur propagation beacons: 4-FSK at 1.46 Hz, callsign, locator and power in 110.6 s transmissions every even UTC minute. Every signal in the 200 Hz WSPR segment above a USB dial frequency.";

    /// <summary>Published frequency is the USB dial; the channel is audio 1350–1650 Hz at 375 Hz.</summary>
    public ChannelSpec Channel { get; } = new(AudioCentreHz, 150, WsprDecoder.Rate);

    public IReadOnlyList<double> AutoChannelFrequencies =>
        settings.Current.Wspr.Enabled
            ? frequencies.AutoChannels(Id, settings.Current)
            : [];

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised for every decode (from a decoding thread).</summary>
    public event EventHandler<WsprReception>? Decoded;

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new WsprChannelDecoder(this, context);

    /// <summary>
    /// How long a channel's Flush waits for a slot decode still running in the background. The
    /// engine's channel thread must not hang on a stuck decode; tests on a loaded machine (a shared
    /// CI runner has needed over 30 s) wait for it to finish.
    /// </summary>
    internal TimeSpan FlushWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>"+1.2", "-0.4", "+0.0": rounded first, so a small negative never shows as "-+0.0".</summary>
    internal static string Signed(double value, int decimals)
    {
        var v = Math.Round(value, decimals) + 0.0;
        if (v == 0)
        {
            v = 0;
        }

        return v.ToString(decimals == 0 ? "+0;-0" : "+0." + new string('0', decimals) + ";-0." + new string('0', decimals), CultureInfo.InvariantCulture);
    }

    internal void Report(ChannelContext context, WsprReception r)
    {
        KeyValuePair<string, string>[] fields =
        [
            new("Slot", r.Slot.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)),
            new("Callsign", r.Message.Callsign),
            new("Locator", r.Message.Locator),
            new("Power", r.Message.PowerDbm.ToString(CultureInfo.InvariantCulture) + " dBm"),
            new("SNR", Signed(r.SnrDb, 0) + " dB"),
            new("DT", Signed(r.DtSeconds, 1) + " s"),
            new("Drift", Signed(r.DriftHzPerMinute, 1) + " Hz/min"),
            new("Audio", r.AudioHz.ToString("0", CultureInfo.InvariantCulture) + " Hz"),
            new("Frequency", (r.FrequencyHz / 1e3).ToString("0.000", CultureInfo.InvariantCulture) + " kHz"),
        ];

        context.Emit(new DecodedMessage(Id, r.Slot, r.FrequencyHz, r.Source, r.Message.ToString(), fields, null, r.SnrDb));
        if (!context.IsProbe)
        {
            Decoded?.Invoke(this, r);
        }
    }
}

internal sealed class WsprChannelDecoder : IChannelDecoder
{
    /// <summary>Decoded from this long before the slot (early clocks)…</summary>
    private const double LeadSeconds = 4;

    /// <summary>…to this long after it: the latest end of a transmission 2 s late, plus a margin.</summary>
    private const double EndSeconds = 115;

    private readonly WsprDecoderMode _mode;
    private readonly ChannelContext _context;
    private readonly WsprDecoder _decoder;
    private readonly Complex[] _ring;
    private long _written;
    private DateTimeOffset? _origin;
    private DateTimeOffset? _nextSlot;
    private Task _busy = Task.CompletedTask;
    private long _slots;
    private long _decodes;
    private double? _lastSnr;

    public WsprChannelDecoder(WsprDecoderMode mode, ChannelContext context)
    {
        _mode = mode;
        _context = context;
        _decoder = new WsprDecoder(context.SampleRate);
        _ring = new Complex[(int)((WsprDecoderMode.SlotSeconds + 5) * context.SampleRate)];
    }

    public ChannelDecoderStats Stats => new(_lastSnr, Interlocked.Read(ref _decodes) > 0, Interlocked.Read(ref _slots), Interlocked.Read(ref _decodes));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _written = 0;
            _nextSlot = SlotStart(time - TimeSpan.FromSeconds(LeadSeconds)) + TimeSpan.FromSeconds(WsprDecoderMode.SlotSeconds);
        }

        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            _ring[_written % _ring.Length] = new Complex(iq[i], iq[i + 1]);
            _written++;
        }

        if (_context.IsProbe)
        {
            return;
        }

        var end = _origin.Value + TimeSpan.FromSeconds(_written / _context.SampleRate);
        while (_nextSlot is { } slot && end >= slot + TimeSpan.FromSeconds(EndSeconds))
        {
            _nextSlot = slot + TimeSpan.FromSeconds(WsprDecoderMode.SlotSeconds);
            if (Window(slot - TimeSpan.FromSeconds(LeadSeconds), slot + TimeSpan.FromSeconds(EndSeconds)) is not { } window)
            {
                continue;
            }

            if (!_busy.IsCompleted)
            {
                continue;
            }

            _busy = Task.Run(() => DecodeSlot(slot, window.Samples, window.Start));
        }
    }

    public void Flush()
    {
        if (_context.IsProbe && _origin is { } origin && _written > 0)
        {
            var n = (int)Math.Min(_written, _ring.Length);
            var samples = new Complex[n];
            for (var i = 0; i < n; i++)
            {
                samples[i] = _ring[(_written - n + i) % _ring.Length];
            }

            var start = origin + TimeSpan.FromSeconds((_written - n) / _context.SampleRate);
            DecodeSlot(SlotStart(start + TimeSpan.FromSeconds(LeadSeconds)), samples, start);
        }

        _busy.Wait(_mode.FlushWait);
        _origin = null;
        _nextSlot = null;
        _written = 0;
    }

    public void Dispose()
    {
        _busy.Wait(TimeSpan.FromSeconds(10));
    }

    internal static DateTimeOffset SlotStart(DateTimeOffset time)
    {
        var seconds = time.ToUnixTimeMilliseconds() / 1000.0;
        var slot = Math.Floor(seconds / WsprDecoderMode.SlotSeconds) * WsprDecoderMode.SlotSeconds;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(slot * 1000));
    }

    private (Complex[] Samples, DateTimeOffset Start)? Window(DateTimeOffset from, DateTimeOffset to)
    {
        var rate = _context.SampleRate;
        var first = (long)Math.Round((from - _origin!.Value).TotalSeconds * rate);
        var last = (long)Math.Round((to - _origin.Value).TotalSeconds * rate);
        first = Math.Max(first, Math.Max(0, _written - _ring.Length));
        last = Math.Min(last, _written);

        // Less than a whole transmission: nothing to decode.
        if (last - first < WsprCodec.Symbols * WsprCodec.SymbolSeconds * rate)
        {
            return null;
        }

        var samples = new Complex[last - first];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = _ring[(first + i) % _ring.Length];
        }

        return (samples, _origin.Value + TimeSpan.FromSeconds(first / rate));
    }

    private void DecodeSlot(DateTimeOffset slot, Complex[] samples, DateTimeOffset start)
    {
        Interlocked.Increment(ref _slots);
        IReadOnlyList<WsprDecode> results;
        try
        {
            results = _decoder.Decode(samples);
        }
        catch (Exception)
        {
            return;
        }

        foreach (var d in results)
        {
            var audio = WsprDecoderMode.AudioCentreHz + d.FrequencyHz;
            var dt = (start - slot).TotalSeconds + d.StartSeconds - WsprDecoderMode.StartSeconds;
            Interlocked.Increment(ref _decodes);
            _lastSnr = d.SnrDb;
            _mode.Report(_context, new WsprReception(slot, _context.FrequencyHz + audio, audio, dt, d.DriftHzPerMinute, d.SnrDb, d.Message, _context.Source));
        }
    }
}
