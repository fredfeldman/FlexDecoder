using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk.Rtty;

/// <summary>ITA2 (Baudot) 5-bit code: bit 0 is the first data bit sent; 1 is mark.</summary>
public static class Ita2
{
    public const int Letters = 0x1F;
    public const int Figures = 0x1B;
    public const int Space = 0x04;

    private const string LetterTable = "\0E\nA SIU\rDRJNFCKTZLWHYPQOBG\u000eMXV\u000f";

    // ITA2 figures (as DWD and most utility stations use): ' for S, + for Z, = for V, £ shown as #.
    private const string FigureTable = "\u00003\n- '87\r\u00054\u0007,!:(5+)2#6019?&\u000e./=\u000f";

    /// <summary>The character for <paramref name="code"/>, or '\0' for null, shifts and bells.</summary>
    public static char Decode(int code, bool figures)
    {
        var c = (figures ? FigureTable : LetterTable)[code & 0x1F];
        return c is '\u000e' or '\u000f' or '\u0005' or '\u0007' ? '\0' : c;
    }

    /// <summary>Code and shift for a character; null if ITA2 has no such character.</summary>
    public static (int Code, bool? Figures)? Encode(char c)
    {
        c = char.ToUpperInvariant(c);
        if (c is ' ' or '\r' or '\n')
        {
            return (LetterTable.IndexOf(c), null);
        }

        var l = LetterTable.IndexOf(c);
        if (l > 0)
        {
            return (l, false);
        }

        var f = FigureTable.IndexOf(c);
        return f > 0 ? (f, true) : null;
    }
}

/// <summary>One received character code: 5 bits ITA2, or 7 / 8 bits ASCII.</summary>
public readonly record struct RttyCode(int Code, long Sample, int Bits = 5);

/// <summary>What the receiver has settled on.</summary>
public sealed record RttySettings(double Baud, double ShiftHz, double CentreHz, bool Inverted, int DataBits = 5)
{
    /// <summary>"ITA2", "ASCII 7-bit" or "ASCII 8-bit".</summary>
    public string Code => DataBits == 5 ? "ITA2" : $"ASCII {DataBits}-bit";
}

/// <summary>
/// Asynchronous RTTY: start bit, five ITA2 data bits, stop bit(s). Speed, shift, centre and polarity
/// are all found: the tones from the spectrum, the speed and polarity by running a character framer
/// for every common speed both ways round and listening to whichever frames characters cleanly.
/// </summary>
public sealed class RttyReceiver
{
    /// <summary>Speeds tried: amateur and utility Baudot (45.45–100), ASCII teleprinter (110) and fast FSK (150, 200).</summary>
    public static IReadOnlyList<double> Bauds { get; } = [45.45, 50, 75, 100, 110, 150, 200];

    /// <summary>Shifts tried, Hz.</summary>
    public static IReadOnlyList<double> Shifts { get; } = [85, 170, 200, 340, 400, 425, 450, 500, 600, 850, 1000];

    /// <summary>Character widths tried: ITA2 (5) and ASCII (7, 8).</summary>
    public static IReadOnlyList<int> DataBits { get; } = [5, 7, 8];

    private const double EstimateSeconds = 2;
    private const double MinimumToneDb = 8;

    private readonly double _sampleRate;
    private readonly double _searchHz;
    private readonly List<Candidate> _candidates = [];
    private readonly FskToneEstimator _estimator;
    private readonly IReadOnlyList<double> _shifts;
    private long _samplesSinceEstimate;
    private long _sample;
    private Framer? _active;

    /// <param name="baud">A known speed, or null to find it.</param>
    /// <param name="shiftHz">A known shift, or null to find it.</param>
    /// <param name="searchHz">How far from the channel frequency the signal centre may be.</param>
    public RttyReceiver(double sampleRate, double? baud = null, double? shiftHz = null, double searchHz = 250)
    {
        _sampleRate = sampleRate;
        _searchHz = searchHz;
        _shifts = shiftHz is { } s ? [s] : Shifts;
        _estimator = new FskToneEstimator(sampleRate, 2.5);
        foreach (var b in baud is { } known ? [known] : Bauds)
        {
            _candidates.Add(new Candidate(new FskDemodulator(sampleRate, b, shiftHz ?? 170), sampleRate / b));
        }
    }

    /// <summary>Speed, shift and polarity being printed; null while nothing frames cleanly.</summary>
    public RttySettings? Settings => _active is { } a
        ? new RttySettings(a.Owner.Demodulator.Baud, a.Owner.Demodulator.ShiftHz, a.Owner.Demodulator.CentreHz, a.Inverted, a.Bits)
        : null;

    /// <summary>Latest weaker-tone level over the noise, dB.</summary>
    public double? ToneDb { get; private set; }

    public void Process(ReadOnlySpan<float> iq, List<RttyCode> output)
    {
        _estimator.Add(iq);
        _samplesSinceEstimate += iq.Length / 2;
        if (_samplesSinceEstimate >= EstimateSeconds * _sampleRate)
        {
            _samplesSinceEstimate = 0;
            if (_estimator.Estimate(_shifts, _searchHz) is { } tones)
            {
                ToneDb = tones.WeakerToneDb;
                var d = _candidates[0].Demodulator;
                if (tones.WeakerToneDb >= MinimumToneDb
                    && (Math.Abs(tones.CentreHz - d.CentreHz) > 3 || tones.ShiftHz != d.ShiftHz))
                {
                    foreach (var c in _candidates)
                    {
                        c.Demodulator.Tune(tones.CentreHz, tones.ShiftHz);
                    }
                }
            }

            _estimator.Reset();
        }

        var soft = new List<float>(iq.Length / 2);
        foreach (var c in _candidates)
        {
            soft.Clear();
            c.Demodulator.Process(iq, soft);
            foreach (var f in c.Framers)
            {
                var sign = f.Inverted ? -1 : 1;
                for (var i = 0; i < soft.Count; i++)
                {
                    f.Add(sign * soft[i], _sample + i);
                }
            }
        }

        _sample += iq.Length / 2;
        Choose(output);
        if (_active is not null)
        {
            output.AddRange(_active.Take());
        }

        foreach (var f in _candidates.SelectMany(c => c.Framers))
        {
            if (f != _active)
            {
                f.Discard();
            }
        }
    }

    /// <summary>Input broke: forget the run.</summary>
    public void Reset()
    {
        _active = null;
        _estimator.Reset();
        foreach (var f in _candidates.SelectMany(c => c.Framers))
        {
            f.Reset();
        }
    }

    private void Choose(List<RttyCode> output)
    {
        // Ties go to the narrower character (an ASCII framer can frame Baudot letters by luck, rarely the reverse).
        var best = _candidates.SelectMany(c => c.Framers).MaxBy(f => f.Score - (0.01 * f.Bits))!;
        if (_active is not null && _active.Score < 0.4)
        {
            _active = null;
        }

        if (best.Score >= 0.65 && best.Characters >= 8 && (_active is null || best.Score > _active.Score + 0.05))
        {
            _active?.Discard();
            _active = best;

            // The characters it framed cleanly just before winning belong to the text too.
            output.AddRange(best.TakeRecentRun());
        }
    }

    private sealed class Candidate
    {
        public Candidate(FskDemodulator demodulator, double samplesPerBit)
        {
            Demodulator = demodulator;
            Framers = [.. DataBits.SelectMany(bits => new[] { new Framer(this, samplesPerBit, false, bits), new Framer(this, samplesPerBit, true, bits) })];
        }

        public FskDemodulator Demodulator { get; }

        /// <summary>Every character width, each normal and inverted.</summary>
        public IReadOnlyList<Framer> Framers { get; }
    }

    /// <summary>
    /// Start-bit framing on the soft stream. The sliding matched filter crosses zero half a bit
    /// after the start edge and is best at the end of each bit: bit k is read (k + ½) bits after
    /// the crossing; bit 0 is the start bit (space), bits 1–<paramref name="bits"/> data, the next the stop bit (mark).
    /// </summary>
    private sealed class Framer(Candidate owner, double samplesPerBit, bool inverted, int bits)
    {
        private readonly List<RttyCode> _ready = [];
        private readonly Queue<(RttyCode Code, bool Ok)> _recent = new();
        private float _previous;
        private double? _crossing;
        private int _bit;
        private int _code;
        private double _confidence;

        public Candidate Owner { get; } = owner;

        public bool Inverted { get; } = inverted;

        public int Bits { get; } = bits;

        public double Score { get; private set; }

        public int Characters { get; private set; }

        public void Add(float v, long sample)
        {
            if (_crossing is null)
            {
                if (_previous > 0 && v <= 0)
                {
                    var t = _previous / (_previous - v);
                    _crossing = sample - 1 + t;
                    _bit = 0;
                    _code = 0;
                    _confidence = 0;
                }
            }
            else if (sample >= _crossing.Value + ((_bit + 0.5) * samplesPerBit))
            {
                var mark = v > 0;
                _confidence += Math.Abs(v);
                if (_bit == 0 && mark)
                {
                    // A glitch, not a start bit.
                    _crossing = null;
                }
                else if (_bit >= 1 && _bit <= bits)
                {
                    _code |= (mark ? 1 : 0) << (_bit - 1);
                }
                else if (_bit == bits + 1)
                {
                    var start = (long)_crossing.Value;
                    Framed(new RttyCode(_code, start, bits), mark, _confidence / (bits + 2));
                    _crossing = null;
                }

                _bit++;
            }

            _previous = v;
        }

        /// <summary>
        /// Score: framing success weighted by how decisive the samples were. A framer at a nearby
        /// wrong speed still frames many characters but reads bits near their edges, where the
        /// soft values are weak.
        /// </summary>
        private void Framed(RttyCode code, bool ok, double confidence)
        {
            Score = (0.9 * Score) + (ok ? 0.1 * confidence : 0);
            Characters++;
            _recent.Enqueue((code, ok));
            if (_recent.Count > 24)
            {
                _recent.Dequeue();
            }

            if (ok)
            {
                _ready.Add(code);
            }
        }

        public IEnumerable<RttyCode> Take()
        {
            var taken = _ready.ToList();
            _ready.Clear();
            return taken;
        }

        public void Discard() => _ready.Clear();

        /// <summary>The cleanly framed characters since the last framing error.</summary>
        public IEnumerable<RttyCode> TakeRecentRun()
        {
            var run = _recent.Reverse().TakeWhile(r => r.Ok).Select(r => r.Code).Reverse().ToList();
            _ready.Clear();
            return run;
        }

        public void Reset()
        {
            _crossing = null;
            _previous = 0;
            Score = 0;
            Characters = 0;
            _recent.Clear();
            _ready.Clear();
        }
    }
}

/// <summary>ITA2 codes to text, with letters/figures shifts and optional unshift on space.</summary>
public sealed class RttyTextDecoder(bool unshiftOnSpace = true)
{
    private bool _figures;

    /// <summary>The character for a code of any width (ASCII codes print directly).</summary>
    public char? Decode(RttyCode code)
    {
        if (code.Bits == 5)
        {
            return Decode(code.Code);
        }

        var c = (char)(code.Code & 0x7F);
        return c is '\n' or '\r' || (c >= ' ' && c < '\u007f') ? c : null;
    }

    public char? Decode(int code)
    {
        switch (code)
        {
            case Ita2.Letters:
                _figures = false;
                return null;
            case Ita2.Figures:
                _figures = true;
                return null;
            case Ita2.Space when unshiftOnSpace:
                _figures = false;
                return ' ';
        }

        var c = Ita2.Decode(code, _figures);
        return c == '\0' ? null : c;
    }

    public void Reset() => _figures = false;
}

/// <summary>Text to RTTY bits (true = mark), for tests: idle mark, then start, 5 data, 1.5 stop bits per character.</summary>
public static class RttyEncoder
{
    /// <summary>Bits at twice the baud rate (half-bit resolution, for the 1.5 stop bits).</summary>
    public static bool[] EncodeHalfBits(string text, double idleBits = 20)
    {
        var halves = new List<bool>();
        void Bit(bool mark, int count = 2)
        {
            for (var i = 0; i < count; i++)
            {
                halves.Add(mark);
            }
        }

        Bit(true, (int)(idleBits * 2));
        bool? figures = null;
        void Char(int code)
        {
            Bit(false);
            for (var k = 0; k < 5; k++)
            {
                Bit(((code >> k) & 1) == 1);
            }

            Bit(true, 3);
        }

        Char(Ita2.Letters);
        figures = false;
        foreach (var ch in text)
        {
            if (Ita2.Encode(ch) is not { } e)
            {
                continue;
            }

            if (e.Figures is { } f && f != figures)
            {
                Char(f ? Ita2.Figures : Ita2.Letters);
                figures = f;
            }

            Char(e.Code);
            if (e.Code == Ita2.Space)
            {
                // Receivers that unshift on space expect FIGS again after it.
                figures = false;
            }
        }

        Bit(true, (int)(idleBits * 2));
        return [.. halves];
    }

    /// <summary>ASCII at half-bit resolution: start, <paramref name="dataBits"/> (LSB first), <paramref name="stopBits"/> stop bits.</summary>
    public static bool[] EncodeAsciiHalfBits(string text, int dataBits = 7, double stopBits = 1, double idleBits = 20)
    {
        var halves = new List<bool>();
        void Bit(bool mark, int count = 2)
        {
            for (var i = 0; i < count; i++)
            {
                halves.Add(mark);
            }
        }

        Bit(true, (int)(idleBits * 2));
        foreach (var ch in text)
        {
            Bit(false);
            for (var k = 0; k < dataBits; k++)
            {
                Bit(((ch >> k) & 1) == 1);
            }

            Bit(true, (int)Math.Round(stopBits * 2));
        }

        Bit(true, (int)(idleBits * 2));
        return [.. halves];
    }
}
