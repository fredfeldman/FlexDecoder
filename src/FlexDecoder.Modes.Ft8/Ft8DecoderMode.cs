using System.Globalization;
using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Ft8;

/// <summary>An FT8 or FT4 decode with where and when it was heard.</summary>
/// <param name="Slot">UTC start of the slot (15 s for FT8, 7.5 s for FT4).</param>
/// <param name="FrequencyHz">RF frequency of tone 0.</param>
/// <param name="AudioHz">Tone 0 above the dial.</param>
/// <param name="DtSeconds">Start time error against the slot (a station's clock).</param>
public sealed record Ft8Reception(DateTimeOffset Slot, double FrequencyHz, double AudioHz, double DtSeconds, double SnrDb, string Text, string Source);

/// <summary>
/// FT8 on the amateur FT8 frequencies in the frequency database: every signal in the 3 kHz
/// above each USB dial frequency, decoded at the end of each 15 s UTC slot.
/// </summary>
public sealed class Ft8DecoderMode(ISettingsService settings, IFrequencyDatabase frequencies)
    : FtxDecoderMode(frequencies, FtxProtocol.Ft8)
{
    public const string ModeId = "ft8";

    public override string Id => ModeId;

    public override string Description => "Amateur weak-signal mode: 8-FSK at 6.25 Hz, LDPC-coded 77-bit messages in 15 s UTC slots. Every signal in the 3 kHz above a USB dial frequency.";

    protected override bool Enabled => settings.Current.Ft8.Enabled;

    protected override RadioRegion Region => RadioRegions.Of(settings.Current);
}

/// <summary>
/// FT4 on the amateur FT4 frequencies in the frequency database: every signal in the 3 kHz
/// above each USB dial frequency, decoded at the end of each 7.5 s UTC slot.
/// </summary>
public sealed class Ft4DecoderMode(ISettingsService settings, IFrequencyDatabase frequencies)
    : FtxDecoderMode(frequencies, FtxProtocol.Ft4)
{
    public const string ModeId = "ft4";

    public override string Id => ModeId;

    public override string Description => "Amateur contest mode: 4-FSK at 20.8 Hz, the FT8 messages and code in 7.5 s UTC slots. Every signal in the 3 kHz above a USB dial frequency.";

    protected override bool Enabled => settings.Current.Ft4.Enabled;

    protected override RadioRegion Region => RadioRegions.Of(settings.Current);
}

/// <summary>What FT8 and FT4 share: auto channels, slot timing, reporting and the clock check.</summary>
public abstract class FtxDecoderMode(IFrequencyDatabase frequencies, FtxProtocol protocol) : IAutoChannelMode
{
    /// <summary>The passband centre, 1500 Hz above the dial: audio 0–3000 Hz.</summary>
    public const double AudioCentreHz = 1500;

    public abstract string Id { get; }

    public string DisplayName => Protocol.Name;

    public ModeCategory Category => ModeCategory.Amateur;

    public abstract string Description { get; }

    public FtxProtocol Protocol { get; } = protocol;

    /// <summary>Published frequency is the USB dial; the channel is audio 0–3000 Hz at 12 kHz.</summary>
    public ChannelSpec Channel { get; } = new(AudioCentreHz, 1500, 12000);

    /// <summary>
    /// A slot and four fifths of a transmission, so that most of some transmission is held however
    /// the capture falls on the slots: FT8 26 s, FT4 12 s. (On a busy 40 m recording FT8 captures
    /// of 25 s decoded in every window, 18 s in three windows of four, 13 s or less in few or none.)
    /// </summary>
    public double ProbeSeconds => Math.Ceiling(Protocol.SlotSeconds
        + (0.8 * (Protocol.FrameSymbols + (2 * Protocol.RampSymbols)) * Protocol.SymbolSeconds));

    public IReadOnlyList<double> AutoChannelFrequencies =>
        Enabled
            ? frequencies.AutoChannels(Id, Region)
            : [];

    protected abstract bool Enabled { get; }

    /// <summary>The region whose channels are used.</summary>
    protected abstract RadioRegion Region { get; }

    /// <summary>Callsigns heard on every channel, for messages that carry only a hash of one.</summary>
    public CallsignHashes Hashes { get; } = new();

    public event EventHandler? AutoChannelsChanged;

    /// <summary>Raised for every decode (from a decoding thread).</summary>
    public event EventHandler<Ft8Reception>? Decoded;

    /// <summary>Time errors (DT) of the recent decodes, for the clock check.</summary>
    private readonly Queue<double> _recentDt = new();
    private DateTimeOffset _lastClockWarning = DateTimeOffset.MinValue;

    /// <summary>Decodes the clock check needs before it judges.</summary>
    public const int ClockSampleSize = 15;

    /// <summary>Median time error past which the PC clock is reported as off.</summary>
    public const double ClockToleranceSeconds = 0.5;

    /// <summary>
    /// The PC clock's error as FT8 sees it: the median DT of the recent decodes (stations' own
    /// clocks scatter around UTC, so the median is this receiver's offset); null until enough
    /// decodes. Positive: signals arrive late, i.e. the PC clock is fast.
    /// </summary>
    public double? ClockOffsetSeconds
    {
        get
        {
            lock (_recentDt)
            {
                if (_recentDt.Count < ClockSampleSize)
                {
                    return null;
                }

                var a = _recentDt.Order().ToArray();
                return a[a.Length / 2];
            }
        }
    }

    public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

    public IChannelDecoder CreateDecoder(ChannelContext context) => new FtxChannelDecoder(this, context);

    /// <summary>"+1.2", "-0.4", "+0.0": rounded first, so a small negative never shows as "-+0.0".</summary>
    internal static string Signed(double value, int decimals)
    {
        var v = Math.Round(value, decimals) + 0.0;
        if (v == 0)
        {
            v = 0; // no negative zero
        }

        return v.ToString(decimals == 0 ? "+0;-0" : "+0." + new string('0', decimals) + ";-0." + new string('0', decimals), CultureInfo.InvariantCulture);
    }

    internal void Report(ChannelContext context, Ft8Reception r)
    {
        KeyValuePair<string, string>[] fields =
        [
            new("Slot", r.Slot.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
            new("SNR", Signed(r.SnrDb, 0) + " dB"),
            new("DT", Signed(r.DtSeconds, 1) + " s"),
            new("Audio", r.AudioHz.ToString("0", CultureInfo.InvariantCulture) + " Hz"),
            new("Frequency", (r.FrequencyHz / 1e3).ToString("0.000", CultureInfo.InvariantCulture) + " kHz"),
        ];

        // No raw text: the CRC already vouches for it, so it is not judged as free text.
        context.Emit(new DecodedMessage(Id, r.Slot, r.FrequencyHz, r.Source, r.Text, fields, null, r.SnrDb));
        if (context.IsProbe)
        {
            return;
        }

        Decoded?.Invoke(this, r);
        lock (_recentDt)
        {
            _recentDt.Enqueue(r.DtSeconds);
            while (_recentDt.Count > 50)
            {
                _recentDt.Dequeue();
            }
        }

        // At most one warning every ten minutes.
        if (ClockOffsetSeconds is { } offset && Math.Abs(offset) > ClockToleranceSeconds && r.Slot - _lastClockWarning > TimeSpan.FromMinutes(10))
        {
            _lastClockWarning = r.Slot;
            var text = string.Create(CultureInfo.InvariantCulture,
                $"PC clock looks {Math.Abs(offset):0.0} s {(offset > 0 ? "fast" : "slow")}: the median time error of the last {DisplayName} decodes. {DisplayName} decodes best within about 1 s of UTC; synchronise the Windows clock.");
            context.Emit(new DecoderStatus(Id, r.Slot, r.FrequencyHz, r.Source, text));
        }
    }
}

internal sealed class FtxChannelDecoder : IChannelDecoder
{
    /// <summary>Samples decoded for a slot start before it (early clocks) and run to its end.</summary>
    private const double LeadSeconds = 0.5;

    private readonly FtxDecoderMode _mode;
    private readonly FtxProtocol _p;
    private readonly ChannelContext _context;
    private readonly Ft8Decoder _decoder;
    private readonly Complex[] _ring;
    private long _written;
    private DateTimeOffset? _origin;
    private DateTimeOffset? _nextSlot;
    private Task _busy = Task.CompletedTask;
    private readonly List<Complex>? _probe;
    private long _slots;
    private long _decodes;
    private double? _lastSnr;

    public FtxChannelDecoder(FtxDecoderMode mode, ChannelContext context)
    {
        _mode = mode;
        _p = mode.Protocol;
        _context = context;
        _decoder = new Ft8Decoder(context.SampleRate, FtxDecoderMode.AudioCentreHz, context.IsProbe ? null : mode.Hashes, _p);

        // A slot and a little more: FT8 17 s, FT4 9.5 s.
        _ring = new Complex[(int)((_p.SlotSeconds + 2) * context.SampleRate)];
        _probe = context.IsProbe ? [] : null;
    }

    public ChannelDecoderStats Stats => new(_lastSnr, Interlocked.Read(ref _decodes) > 0, Interlocked.Read(ref _slots), Interlocked.Read(ref _decodes));

    public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
    {
        if (_origin is null)
        {
            _origin = time;
            _written = 0;
            _nextSlot = SlotStart(time) + TimeSpan.FromSeconds(_p.SlotSeconds);
        }

        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            _ring[_written % _ring.Length] = new Complex(iq[i], iq[i + 1]);
            _written++;
        }

        if (_probe is not null)
        {
            // A trial decode keeps the whole capture: a 17 s ring may hold no complete transmission.
            for (var i = 0; i + 1 < iq.Length; i += 2)
            {
                _probe.Add(new Complex(iq[i], iq[i + 1]));
            }

            return;
        }

        // A slot is decoded once its 15 s are in, on another thread so the channel keeps up.
        var end = _origin.Value + TimeSpan.FromSeconds(_written / _context.SampleRate);
        while (_nextSlot is { } slot && end >= slot + TimeSpan.FromSeconds(_p.SlotSeconds))
        {
            _nextSlot = slot + TimeSpan.FromSeconds(_p.SlotSeconds);
            if (Window(slot - TimeSpan.FromSeconds(LeadSeconds), slot + TimeSpan.FromSeconds(_p.SlotSeconds)) is not { } window)
            {
                continue;
            }

            if (!_busy.IsCompleted)
            {
                continue; // still decoding the last slot: this one is skipped
            }

            _busy = Task.Run(() => DecodeSlot(slot, window.Samples, window.Start));
        }
    }

    public void Flush()
    {
        // A trial decode: the slots whose transmissions the capture holds best.
        if (_context.IsProbe && _origin is { } origin && _probe is { Count: > 0 } all)
        {
            foreach (var (slot, from, to) in ProbeSlots(origin, all.Count / _context.SampleRate, _p))
            {
                var first = (int)Math.Round((from - origin).TotalSeconds * _context.SampleRate);
                var last = Math.Min(all.Count, (int)Math.Round((to - origin).TotalSeconds * _context.SampleRate));
                DecodeSlot(slot, [.. all.GetRange(first, last - first)], origin + TimeSpan.FromSeconds(first / _context.SampleRate));
            }
        }

        _busy.Wait(TimeSpan.FromSeconds(10));
        _origin = null;
        _nextSlot = null;
        _written = 0;
        _probe?.Clear();
    }

    /// <summary>Least share of a transmission a trial decode tries (FT8's code still decodes a strong one cut by a fifth).</summary>
    internal const double ProbeCoverage = 0.6;

    /// <summary>
    /// The slots a trial decode of <paramref name="seconds"/> from <paramref name="origin"/>
    /// decodes: up to two, those whose transmission (from the slot start plus the start offset,
    /// as long as its symbols) the capture covers most, if at least <see cref="ProbeCoverage"/>
    /// of it. Each comes with the stretch to decode: the slot from a little before its start to
    /// its end, cut to the capture.
    /// </summary>
    internal static IReadOnlyList<(DateTimeOffset Slot, DateTimeOffset From, DateTimeOffset To)> ProbeSlots(DateTimeOffset origin, double seconds, FtxProtocol p)
    {
        var end = origin + TimeSpan.FromSeconds(seconds);
        var length = (p.FrameSymbols + (2 * p.RampSymbols)) * p.SymbolSeconds;
        var found = new List<(DateTimeOffset Slot, DateTimeOffset From, DateTimeOffset To, double Coverage)>();
        var originSeconds = origin.ToUnixTimeMilliseconds() / 1000.0;
        for (var s = (Math.Floor(originSeconds / p.SlotSeconds) - 1) * p.SlotSeconds; s < originSeconds + seconds; s += p.SlotSeconds)
        {
            var slot = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(s * 1000));
            var txStart = slot + TimeSpan.FromSeconds(p.StartSeconds);
            var txEnd = txStart + TimeSpan.FromSeconds(length);
            var held = ((txEnd < end ? txEnd : end) - (txStart > origin ? txStart : origin)).TotalSeconds;
            if (held / length >= ProbeCoverage)
            {
                var from = slot - TimeSpan.FromSeconds(LeadSeconds);
                var to = slot + TimeSpan.FromSeconds(p.SlotSeconds);
                found.Add((slot, from > origin ? from : origin, to < end ? to : end, held / length));
            }
        }

        return [.. found.OrderByDescending(f => f.Coverage).Take(2).OrderBy(f => f.Slot).Select(f => (f.Slot, f.From, f.To))];
    }

    public void Dispose()
    {
        _busy.Wait(TimeSpan.FromSeconds(5));
    }

    private DateTimeOffset SlotStart(DateTimeOffset time)
    {
        var seconds = time.ToUnixTimeMilliseconds() / 1000.0;
        var slot = Math.Floor(seconds / _p.SlotSeconds) * _p.SlotSeconds;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(slot * 1000));
    }

    /// <summary>The samples between two times, if the buffer still holds most of them.</summary>
    private (Complex[] Samples, DateTimeOffset Start)? Window(DateTimeOffset from, DateTimeOffset to)
    {
        var rate = _context.SampleRate;
        var first = (long)Math.Round((from - _origin!.Value).TotalSeconds * rate);
        var last = (long)Math.Round((to - _origin.Value).TotalSeconds * rate);
        first = Math.Max(first, Math.Max(0, _written - _ring.Length));
        last = Math.Min(last, _written);

        // Less than a whole transmission (FT8 12.64 s, FT4 5.04 s): nothing to decode.
        if (last - first < (_p.FrameSymbols + (2 * _p.RampSymbols)) * _p.SymbolSeconds * rate)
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
        IReadOnlyList<Ft8Decode> results;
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
            var audio = FtxDecoderMode.AudioCentreHz + d.FrequencyHz;
            var dt = (start - slot).TotalSeconds + d.StartSeconds - _p.StartSeconds;
            Interlocked.Increment(ref _decodes);
            _lastSnr = d.SnrDb;
            _mode.Report(_context, new Ft8Reception(slot, _context.FrequencyHz + audio, audio, dt, d.SnrDb, d.Text, _context.Source));
        }
    }
}
