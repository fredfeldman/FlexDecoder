using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Dmr;

/// <summary>
/// One 30 ms burst as received: its 132 symbols (normalised so the nominal levels are ±1 and ±3),
/// their 264 hard bits, the 24 CACH bits before it, which SYNC it carried (None for a burst taken
/// on the slot clock without one), and where it lay in the input.
/// </summary>
public sealed class DmrBurst
{
    public required double[] Symbols { get; init; }

    public required byte[] Bits { get; init; }

    public required byte[] CachBits { get; init; }

    public DmrSyncKind Sync { get; set; }

    /// <summary>Errors between the centre field and the SYNC pattern, when it carried one.</summary>
    public int SyncErrors { get; set; }

    /// <summary>The demodulator's <see cref="DmrDemodulator.Generation"/> when it took the burst.</summary>
    public int Generation { get; init; }

    /// <summary>0 or 1: alternates every 30 ms from the burst that set the slot clock.</summary>
    public int Phase { get; init; }

    /// <summary>Input sample at the burst's centre.</summary>
    public long Sample { get; init; }

    /// <summary>Signal to noise of the symbols, dB, measured on the SYNC when there was one.</summary>
    public double? SnrDb { get; init; }

    /// <summary>Soft info symbols (98) of a general data burst, for the rate 3/4 trellis.</summary>
    public double[] InfoSymbols
    {
        get
        {
            var s = new double[98];
            Array.Copy(Symbols, 0, s, 0, 49);
            Array.Copy(Symbols, 83, s, 49, 49);
            return s;
        }
    }
}

/// <summary>
/// DMR 4FSK from narrowband FM I/Q (ETSI TS 102 361-1 clause 10): channel filter, FM
/// discriminator, a root raised cosine matched filter (roll-off 0.2), then a correlator for the
/// SYNC patterns. A SYNC sets the slot clock and the levels (it uses only the ±3 symbols, so a
/// least-squares fit gives gain and offset, which also takes out a tuning error); bursts after it
/// are taken every 30 ms on that clock (voice bursts B to F carry no SYNC), each SYNC refining it.
/// </summary>
public sealed class DmrDemodulator
{
    /// <summary>Normalised correlation needed to take a SYNC when no clock is running, and near the expected time when one is.</summary>
    private const double AcquireThreshold = 0.86;
    private const double TrackThreshold = 0.7;

    /// <summary>Centre-field bit errors still read as a SYNC on a burst taken on the clock.</summary>
    private const int ClockSyncErrors = 6;

    private static readonly DmrSyncKind[] VoiceKinds = [DmrSyncKind.BsVoice, DmrSyncKind.MsVoice, DmrSyncKind.Ts1Voice, DmrSyncKind.Ts2Voice];
    private static readonly DmrSyncKind[] AllKinds = [.. Dmr.SyncHex.Keys];

    private readonly double _rate;
    private readonly double _sps;
    private readonly float[] _iqTaps;
    private readonly float[] _iqHistory;
    private int _iqPos;
    private readonly float[] _rrc;
    private readonly float[] _fHistory;
    private int _fPos;
    private float _prevI = 1, _prevQ;
    private readonly float[] _y;
    private readonly int _mask;
    private long _n;

    // Correlator: per voice pattern, symbols less their mean, and the sum of their squares.
    private readonly double[][] _pattern;
    private readonly double[] _patternNorm;
    private readonly int[] _offsets = new int[24];
    private readonly Dictionary<DmrSyncKind, byte[]> _syncBits = [];

    private double _candidateScore;
    private long _candidateAt = -1;
    private int _candidatePattern;

    private bool _locked;

    /// <summary>A burst taken on this clock had a SYNC that read right bit for bit.</summary>
    private bool _confirmed;
    private double _nextCentre;
    private int _phase;
    private DmrSyncKind _nextSync;
    private double _syncCentre;
    private double _syncScore;
    private double _dc, _gain = 1;
    private double? _snr;

    public DmrDemodulator(double sampleRate)
    {
        _rate = sampleRate;
        _sps = sampleRate / Dmr.SymbolRate;
        if (_sps < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "DMR needs at least 14.4 kHz.");
        }

        // ±6.5 kHz before the discriminator: ±1.944 kHz deviation plus 2.88 kHz of baseband.
        _iqTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate), 6500 / sampleRate);
        _iqHistory = new float[_iqTaps.Length * 2];
        _rrc = RootRaisedCosine(_sps, Dmr.RollOff, 6);
        _fHistory = new float[_rrc.Length];

        var size = 1;
        while (size < 400 * _sps)
        {
            size <<= 1;
        }

        _y = new float[size];
        _mask = size - 1;

        _pattern = new double[VoiceKinds.Length][];
        _patternNorm = new double[VoiceKinds.Length];
        for (var p = 0; p < VoiceKinds.Length; p++)
        {
            var s = Dmr.SyncSymbols(VoiceKinds[p]);
            var mean = s.Average();
            _pattern[p] = [.. s.Select(v => v - mean)];
            _patternNorm[p] = Math.Sqrt(_pattern[p].Sum(v => v * v));
        }

        for (var k = 0; k < 24; k++)
        {
            _offsets[k] = (int)Math.Round((23 - k) * _sps);
        }

        foreach (var kind in AllKinds)
        {
            _syncBits[kind] = DmrBits.FromHex(Dmr.SyncHex[kind]);
        }
    }

    public double SampleRate => _rate;

    public long Samples => _n;

    /// <summary>Counts new slot clocks: bursts of different generations are not in step with each other.</summary>
    public int Generation { get; private set; }

    /// <summary>A slot clock is running.</summary>
    public bool Locked => _locked;

    /// <summary>Drops the slot clock (the layer above found nothing on it for a while).</summary>
    public void Unlock()
    {
        _locked = false;
        _candidateAt = -1;
    }

    private List<DmrBurst>? _output;

    public void Process(ReadOnlySpan<float> iq, List<DmrBurst> bursts)
    {
        _output = bursts;
        var count = iq.Length / 2;
        for (var k = 0; k < count; k++)
        {
            _iqHistory[_iqPos] = iq[2 * k];
            _iqHistory[_iqPos + _iqTaps.Length] = iq[(2 * k) + 1];
            float i = 0, q = 0;
            var ip = _iqPos;
            for (var t = 0; t < _iqTaps.Length; t++)
            {
                i += _iqTaps[t] * _iqHistory[ip];
                q += _iqTaps[t] * _iqHistory[ip + _iqTaps.Length];
                ip = ip == 0 ? _iqTaps.Length - 1 : ip - 1;
            }

            _iqPos = _iqPos + 1 == _iqTaps.Length ? 0 : _iqPos + 1;
            var re = (i * _prevI) + (q * _prevQ);
            var im = (q * _prevI) - (i * _prevQ);
            _prevI = i;
            _prevQ = q;
            var hz = re == 0 && im == 0 ? 0 : Math.Atan2(im, re) * _rate / (2 * Math.PI);

            _fHistory[_fPos] = (float)hz;
            double y = 0;
            var p = _fPos;
            for (var t = 0; t < _rrc.Length; t++)
            {
                y += _rrc[t] * _fHistory[p];
                p = p == 0 ? _rrc.Length - 1 : p - 1;
            }

            _fPos = _fPos + 1 == _rrc.Length ? 0 : _fPos + 1;
            _y[_n & _mask] = (float)y;
            Step();
            _n++;
        }

        _output = null;
    }

    private void Step()
    {
        var n = _n;
        if (n >= _offsets[0])
        {
            Search(n);
        }

        // A candidate is final once the correlation has had half a symbol to pass its peak.
        if (_candidateAt >= 0 && n > _candidateAt + (_sps / 2))
        {
            Settle();
        }

        // The burst's last symbol lies 65.5 symbols after its centre.
        if (_locked && n >= (_nextSync == DmrSyncKind.None ? _nextCentre : Math.Max(_nextCentre, _syncCentre)) + (65.5 * _sps) + 2)
        {
            Take();
        }
    }

    /// <summary>Normalised correlation of the 24 symbols ending at <paramref name="n"/> with each voice SYNC (data SYNCs are their negatives).</summary>
    private void Search(long n)
    {
        Span<double> v = stackalloc double[24];
        double mean = 0;
        for (var k = 0; k < 24; k++)
        {
            v[k] = _y[(n - _offsets[k]) & _mask];
            mean += v[k];
        }

        mean /= 24;
        double energy = 0;
        for (var k = 0; k < 24; k++)
        {
            v[k] -= mean;
            energy += v[k] * v[k];
        }

        if (energy <= 0)
        {
            return;
        }

        var norm = Math.Sqrt(energy);
        for (var pi = 0; pi < _pattern.Length; pi++)
        {
            double dot = 0;
            var pat = _pattern[pi];
            for (var k = 0; k < 24; k++)
            {
                dot += pat[k] * v[k];
            }

            var c = dot / (norm * _patternNorm[pi]);
            var threshold = _locked && Near(n) ? TrackThreshold : AcquireThreshold;
            if (Math.Abs(c) < threshold)
            {
                continue;
            }

            if (_candidateAt < 0 || Math.Abs(c) > Math.Abs(_candidateScore))
            {
                _candidateAt = n;
                _candidateScore = c;
                _candidatePattern = pi;
            }
        }
    }

    /// <summary>Within a symbol and a half of where the running clock puts a burst's SYNC.</summary>
    private bool Near(double position)
    {
        var slot = Dmr.SlotSymbols * _sps;

        // The SYNC's last symbol is 11.5 symbols after the burst centre; compare against the nearest slot.
        var d = position - (_nextCentre + (11.5 * _sps));
        d -= Math.Round(d / slot) * slot;
        return Math.Abs(d) < 1.5 * _sps;
    }

    private void Settle()
    {
        var at = _candidateAt;
        var score = _candidateScore;
        var pattern = _candidatePattern;
        _candidateAt = -1;
        var voice = VoiceKinds[pattern];
        var kind = score > 0 ? voice : Complement(voice);

        // Where the SYNC's last symbol sits, to a fraction of a sample, from the correlation either side.
        var before = Correlation(at - 1, pattern);
        var after = Correlation(at + 1, pattern);
        var peak = Math.Abs(score);
        var curve = Math.Abs(before) - (2 * peak) + Math.Abs(after);
        var delta = curve < 0 ? Math.Clamp(0.5 * (Math.Abs(before) - Math.Abs(after)) / curve, -0.5, 0.5) : 0;
        var lastSync = at + delta;

        // The burst centre lies between symbols 65 and 66; the SYNC's last symbol is symbol 77.
        var centre = lastSync - (11.5 * _sps);
        if (_locked && Near(lastSync))
        {
            // A SYNC for the burst the clock is about to take: used for it only once it reads right (in Take).
            var slot = Dmr.SlotSymbols * _sps;
            if (Math.Round((centre - _nextCentre) / slot) == 0 && (_nextSync == DmrSyncKind.None || peak > _syncScore))
            {
                _nextSync = kind;
                _syncCentre = centre;
                _syncScore = peak;
            }

            return;
        }

        if (_locked && peak < AcquireThreshold)
        {
            return;
        }

        _locked = true;
        _confirmed = false;
        Generation++;
        _nextCentre = centre;
        _phase = 0;
        _nextSync = kind;
        _syncCentre = centre;
        _syncScore = peak;
    }

    private double Correlation(long n, int pattern)
    {
        if (n < _offsets[0])
        {
            return 0;
        }

        Span<double> v = stackalloc double[24];
        double mean = 0;
        for (var k = 0; k < 24; k++)
        {
            v[k] = _y[(n - _offsets[k]) & _mask];
            mean += v[k];
        }

        mean /= 24;
        double energy = 0, dot = 0;
        for (var k = 0; k < 24; k++)
        {
            v[k] -= mean;
            energy += v[k] * v[k];
            dot += _pattern[pattern][k] * v[k];
        }

        return energy <= 0 ? 0 : dot / (Math.Sqrt(energy) * _patternNorm[pattern]);
    }

    private static DmrSyncKind Complement(DmrSyncKind voice) => voice switch
    {
        DmrSyncKind.BsVoice => DmrSyncKind.BsData,
        DmrSyncKind.MsVoice => DmrSyncKind.MsData,
        DmrSyncKind.Ts1Voice => DmrSyncKind.Ts1Data,
        _ => DmrSyncKind.Ts2Data,
    };

    /// <summary>Value of the matched filter output at a fractional sample.</summary>
    private double At(double x)
    {
        var i = (long)Math.Floor(x);
        var f = x - i;
        return (_y[i & _mask] * (1 - f)) + (_y[(i + 1) & _mask] * f);
    }

    /// <summary>Takes the burst whose centre is <see cref="_nextCentre"/> and moves the clock on a slot.</summary>
    private void Take()
    {
        var sync = _nextSync;
        var centre = sync != DmrSyncKind.None ? _syncCentre : _nextCentre;
        var raw = Sample(centre);

        if (sync != DmrSyncKind.None)
        {
            // A SYNC from the correlator must also read as one, bit for bit, with the levels it gives.
            var (gain, dc, snr) = (_gain, _dc, _snr);
            Fit(raw, sync);
            if (SyncErrorsOf(raw, sync) > ClockSyncErrors)
            {
                (_gain, _dc, _snr) = (gain, dc, snr);
                if (!_confirmed)
                {
                    // A false start: drop the clock and look again.
                    _locked = false;
                    return;
                }

                // Not a SYNC after all: take the burst where the clock puts it.
                sync = DmrSyncKind.None;
                centre = _nextCentre;
                raw = Sample(centre);
            }
            else
            {
                _confirmed = true;
            }
        }

        if (sync == DmrSyncKind.None)
        {
            // No SYNC came where the clock expected one: see whether the centre field still reads as one.
            sync = BestSync(raw, out var errors);
            if (errors > ClockSyncErrors)
            {
                sync = DmrSyncKind.None;
            }
            else
            {
                Fit(raw, sync);
            }
        }

        var symbols = new double[Dmr.BurstSymbols];
        var bits = new byte[2 * Dmr.BurstSymbols];
        var cach = new byte[2 * Dmr.CachSymbols];
        for (var k = -Dmr.CachSymbols; k < Dmr.BurstSymbols; k++)
        {
            var s = (raw[k + Dmr.CachSymbols] - _dc) / _gain;
            var dibit = Dmr.DibitOf(s > 2 ? 3 : s > 0 ? 1 : s > -2 ? -1 : -3);
            if (k < 0)
            {
                cach[2 * (k + Dmr.CachSymbols)] = (byte)(dibit >> 1);
                cach[(2 * (k + Dmr.CachSymbols)) + 1] = (byte)(dibit & 1);
            }
            else
            {
                symbols[k] = s;
                bits[2 * k] = (byte)(dibit >> 1);
                bits[(2 * k) + 1] = (byte)(dibit & 1);
            }
        }

        var syncErrors = 0;
        if (sync != DmrSyncKind.None)
        {
            var pattern = _syncBits[sync];
            for (var b = 0; b < 48; b++)
            {
                syncErrors += pattern[b] ^ bits[108 + b];
            }
        }

        _output?.Add(new DmrBurst
        {
            Symbols = symbols,
            Bits = bits,
            CachBits = cach,
            Sync = sync,
            SyncErrors = syncErrors,
            Phase = _phase,
            Generation = Generation,
            Sample = (long)centre,
            SnrDb = sync != DmrSyncKind.None ? _snr : null,
        });

        _nextCentre = centre + (Dmr.SlotSymbols * _sps);
        _phase ^= 1;
        _nextSync = DmrSyncKind.None;
    }

    private int SyncErrorsOf(double[] raw, DmrSyncKind sync)
    {
        var pattern = _syncBits[sync];
        var errors = 0;
        for (var k = 0; k < 24; k++)
        {
            var s = (raw[Dmr.CachSymbols + Dmr.CentreFirstSymbol + k] - _dc) / _gain;
            var dibit = Dmr.DibitOf(s > 2 ? 3 : s > 0 ? 1 : s > -2 ? -1 : -3);
            errors += (pattern[2 * k] ^ (dibit >> 1)) + (pattern[(2 * k) + 1] ^ (dibit & 1));
        }

        return errors;
    }

    /// <summary>The CACH and burst symbols around a burst centre, as filtered.</summary>
    private double[] Sample(double centre)
    {
        // Symbol k of the burst (0..131) sits (k − 65.5) symbols from the centre; the CACH is k = −12..−1.
        var raw = new double[Dmr.CachSymbols + Dmr.BurstSymbols];
        for (var k = -Dmr.CachSymbols; k < Dmr.BurstSymbols; k++)
        {
            raw[k + Dmr.CachSymbols] = At(centre + ((k - 65.5) * _sps));
        }

        return raw;
    }

    /// <summary>The SYNC pattern nearest the centre field, judged by the levels now in use.</summary>
    private DmrSyncKind BestSync(double[] raw, out int errors)
    {
        Span<byte> bits = stackalloc byte[48];
        for (var k = 0; k < 24; k++)
        {
            var s = (raw[Dmr.CachSymbols + Dmr.CentreFirstSymbol + k] - _dc) / _gain;
            var dibit = Dmr.DibitOf(s > 2 ? 3 : s > 0 ? 1 : s > -2 ? -1 : -3);
            bits[2 * k] = (byte)(dibit >> 1);
            bits[(2 * k) + 1] = (byte)(dibit & 1);
        }

        var best = DmrSyncKind.None;
        errors = int.MaxValue;
        foreach (var (kind, pattern) in _syncBits)
        {
            var e = 0;
            for (var b = 0; b < 48; b++)
            {
                e += pattern[b] ^ bits[b];
            }

            if (e < errors)
            {
                errors = e;
                best = kind;
            }
        }

        return best;
    }

    /// <summary>Gain and offset from the SYNC symbols by least squares, and the symbol SNR from what is left.</summary>
    private void Fit(double[] raw, DmrSyncKind sync)
    {
        var pattern = Dmr.SyncSymbols(sync);
        double pm = 0, ym = 0;
        for (var k = 0; k < 24; k++)
        {
            pm += pattern[k];
            ym += raw[Dmr.CachSymbols + Dmr.CentreFirstSymbol + k];
        }

        pm /= 24;
        ym /= 24;
        double sxy = 0, sxx = 0;
        for (var k = 0; k < 24; k++)
        {
            var dx = pattern[k] - pm;
            sxy += dx * (raw[Dmr.CachSymbols + Dmr.CentreFirstSymbol + k] - ym);
            sxx += dx * dx;
        }

        var gain = sxy / sxx;
        if (gain <= 0)
        {
            return;
        }

        var dc = ym - (gain * pm);
        double residual = 0;
        for (var k = 0; k < 24; k++)
        {
            var e = raw[Dmr.CachSymbols + Dmr.CentreFirstSymbol + k] - ((gain * pattern[k]) + dc);
            residual += e * e;
        }

        _gain = gain;
        _dc = dc;

        // The symbols' mean power is 5 (±1, ±3 equally likely) in units of the ±1 level.
        var noise = Math.Max(residual / 22, 1e-9);
        _snr = Math.Round(10 * Math.Log10(5 * gain * gain / noise), 1);
    }

    /// <summary>A root raised cosine for a possibly fractional number of samples per symbol, with unit gain at DC.</summary>
    internal static float[] RootRaisedCosine(double sps, double beta, int spanSymbols)
    {
        var half = (int)Math.Ceiling(spanSymbols * sps);
        var h = new double[(2 * half) + 1];
        for (var i = 0; i < h.Length; i++)
        {
            var t = (i - half) / sps;
            double v;
            if (Math.Abs(t) < 1e-9)
            {
                v = 1 - beta + (4 * beta / Math.PI);
            }
            else if (Math.Abs(Math.Abs(t) - (1 / (4 * beta))) < 1e-9)
            {
                var a = Math.PI / (4 * beta);
                v = beta / Math.Sqrt(2) * (((1 + (2 / Math.PI)) * Math.Sin(a)) + ((1 - (2 / Math.PI)) * Math.Cos(a)));
            }
            else
            {
                v = (Math.Sin(Math.PI * t * (1 - beta)) + (4 * beta * t * Math.Cos(Math.PI * t * (1 + beta))))
                    / (Math.PI * t * (1 - Math.Pow(4 * beta * t, 2)));
            }

            h[i] = v;
        }

        var sum = h.Sum();
        return [.. h.Select(v => (float)(v / sum))];
    }
}
