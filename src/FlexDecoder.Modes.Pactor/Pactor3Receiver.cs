using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Pactor;

internal enum Pactor3BurstKind
{
    Packet,
    Control,
}

/// <summary>
/// One PACTOR-III burst as heard. <see cref="Level"/> comes from the tones in use and the
/// modulation (levels 3 and 4 share their tones; 3 is DBPSK, 4 DQPSK); <see cref="Header"/> is
/// the variable header's index once one matched, with <see cref="HeaderErrors"/> of its 32 bits wrong.
/// </summary>
internal sealed record Pactor3Burst(
    long Start,
    long Length,
    Pactor3BurstKind Kind,
    int Level,
    string Modulation,
    double OffsetHz,
    double ToneSnrDb,
    int? Header,
    int HeaderErrors,
    Pactor3HeaderLayout? Layout,
    int ConstantMatches,
    int ConstantTones)
{
    public bool? Request => Header is { } h ? Pactor3Protocol.HeaderFields(h).Request : null;

    public bool? LongCycle => Header is { } h ? Pactor3Protocol.HeaderFields(h).LongCycle : null;

    /// <summary>Whether the header's speed level (modulo 4) agrees with the measured one; null without a header.</summary>
    public bool? HeaderAgrees => Header is { } h ? Pactor3Protocol.HeaderFields(h).LevelModulo4 == Level % 4 : null;
}

/// <summary>
/// PACTOR-III monitor: finds bursts by their power, then per burst the frequency offset (the
/// 120 Hz tone grid, ±100 Hz), the tones in use, symbol timing (10 ms), the modulation (DBPSK or
/// DQPSK, from the symbols' phase changes) and the variable packet header (matched against the 16
/// published codes in every layout the description allows, until one layout has matched twice).
/// User data is not decoded: the code, interleaver and compression tables are unpublished.
/// </summary>
internal sealed class Pactor3Receiver
{
    private const double StartRatio = 2.2;
    private const double EndRatio = 1.5;
    private const double HeaderEndRatio = 2.5;
    private const double MaxBurstSeconds = 4.5;
    private const double BufferSeconds = 6;

    /// <summary>Control signals are short bursts on tones 5 and 12 only; a level-1 packet is the same two tones but long.</summary>
    private const int MaxControlSymbols = 40;

    private const int MaxHeaderErrors = 3;

    /// <summary>A grid position is taken as a tone in use above this many times the noise (4 dB).</summary>
    private const double OnRatio = 2.5;

    /// <summary>Symbols per block when measuring tone power.</summary>
    private const int PowerBlock = 4;
    private const int LockAfter = 2;

    private readonly double _rate;
    private readonly int _symbol;

    /// <summary>Symbol filter length: 1/120 s, so that the neighbouring tones fall in its nulls.</summary>
    private readonly int _filter;
    private readonly float[] _ring;
    private readonly int _length;
    private readonly Dictionary<Pactor3HeaderLayout, int> _layoutHits = [];

    /// <summary>Input power, for the noise per tone the analysis compares against.</summary>
    private readonly Meter _raw;

    /// <summary>Power within the signal's ±1.2 kHz, for finding bursts.</summary>
    private readonly Meter _band;

    /// <summary>Power on the two header tones (±125 Hz each), which every packet and control signal carries.</summary>
    private readonly Meter _header;

    /// <summary>The same over 10 ms, to see the short gaps between packet and control signal; noisier, so held to a higher bar.</summary>
    private readonly Meter _headerFast;
    private readonly BandFilter _bandFilter;
    private readonly ToneFilter _toneA;
    private readonly ToneFilter _toneB;
    private long _n = -1;
    private bool _inBurst;
    private long _burstStart;
    private int _quiet;

    public Pactor3Receiver(double sampleRate)
    {
        _rate = sampleRate;
        _symbol = Math.Max(1, (int)Math.Round(sampleRate / Pactor3Protocol.SymbolRate));
        _filter = Math.Max(1, (int)Math.Round(sampleRate / Pactor3Protocol.ToneSpacingHz));
        _length = (int)(BufferSeconds * sampleRate);
        _ring = new float[2 * _length];
        _raw = new Meter(_symbol);
        _band = new Meter(_symbol);
        _header = new Meter(4 * _symbol);
        _headerFast = new Meter(_symbol);
        _bandFilter = new BandFilter(FirDesign.LowPass(FirDesign.TapsForTransition(300 / sampleRate), 1200 / sampleRate));
        _toneA = new ToneFilter(sampleRate, Pactor3Protocol.ToneOffsetHz(Pactor3Protocol.HeaderToneA));
        _toneB = new ToneFilter(sampleRate, Pactor3Protocol.ToneOffsetHz(Pactor3Protocol.HeaderToneB));
    }

    public double SampleRate => _rate;

    public long Samples => _n + 1;

    /// <summary>Noise power per sample between bursts.</summary>
    public double NoiseFloor => _raw.Floor;

    /// <summary>The header layout settled on, once one has matched <see cref="LockAfter"/> packets.</summary>
    public Pactor3HeaderLayout? Layout { get; private set; }

    /// <summary>Tone SNR of the last burst, dB.</summary>
    public double? LastSnrDb { get; private set; }

    public void Process(ReadOnlySpan<float> iq, List<Pactor3Burst> bursts)
    {
        for (var i = 0; i < iq.Length / 2; i++)
        {
            _n++;
            var at = (int)(_n % _length);
            float re = iq[2 * i], im = iq[(2 * i) + 1];
            _ring[2 * at] = re;
            _ring[(2 * at) + 1] = im;
            _raw.Add((re * re) + (im * im));
            _band.Add(_bandFilter.Power(re, im));
            var tones = _toneA.Power(re, im) + _toneB.Power(re, im);
            _header.Add(tones);
            _headerFast.Add(tones);
            if (_n < 10 * _symbol)
            {
                // Warm-up: the windows are filling; take the floors as they come.
                var started = _n >= 4 * _symbol;
                _raw.WarmUp(started);
                _band.WarmUp(started);
                _header.WarmUp(started);
                _headerFast.WarmUp(started);
                continue;
            }

            if (!_inBurst)
            {
                _raw.Track();
                _band.Track();
                _header.Track();
                _headerFast.Track();
                if (_band.Ratio > StartRatio || _header.Ratio > StartRatio)
                {
                    _inBurst = true;
                    _quiet = 0;
                    _burstStart = _n - _header.Window;
                }

                continue;
            }

            _quiet = _band.Ratio < EndRatio && _headerFast.Ratio < HeaderEndRatio ? _quiet + 1 : 0;
            if (_quiet >= _symbol)
            {
                Analyse(_burstStart, _n - _quiet, bursts);
                _inBurst = false;
            }
            else if (_n - _burstStart > MaxBurstSeconds * _rate)
            {
                Analyse(_burstStart, _n, bursts);
                _burstStart = _n;
            }
        }
    }

    public void Flush(List<Pactor3Burst> bursts)
    {
        if (_inBurst)
        {
            Analyse(_burstStart, _n, bursts);
            _inBurst = false;
        }
    }

    private void Analyse(long start, long end, List<Pactor3Burst> bursts)
    {
        if (end - start < 5 * _symbol)
        {
            return;
        }

        // The burst with a symbol of margin either side, from the ring buffer.
        var from = Math.Max(start - _symbol, _n - _length + 1);
        var to = Math.Min(end + _symbol, _n);
        var count = (int)(to - from + 1);
        if (count < 6 * _symbol)
        {
            return;
        }

        var x = new float[2 * count];
        for (var i = 0; i < count; i++)
        {
            var at = (int)((from + i) % _length);
            x[2 * i] = _ring[2 * at];
            x[(2 * i) + 1] = _ring[(2 * at) + 1];
        }

        Measure(x, from, bursts, 0);
    }

    /// <summary>
    /// Mean power of 40 ms blocks of the signal mixed down from <paramref name="hz"/>: narrow enough
    /// (25 Hz) that a tone 120 Hz away adds little, so unused grid positions stand out.
    /// </summary>
    private double TonePower(float[] x, double hz)
    {
        var w = -2 * Math.PI * hz / _rate;
        double sum = 0;
        var blocks = 0;
        double cr = 1, ci = 0;
        double sr = Math.Cos(w), si = Math.Sin(w);
        double br = 0, bi = 0;
        var k = 0;
        for (var i = 0; i < x.Length / 2; i++)
        {
            br += (x[2 * i] * cr) - (x[(2 * i) + 1] * ci);
            bi += (x[2 * i] * ci) + (x[(2 * i) + 1] * cr);
            (cr, ci) = ((cr * sr) - (ci * si), (cr * si) + (ci * sr));
            if (++k == PowerBlock * _symbol)
            {
                sum += (br * br) + (bi * bi);
                blocks++;
                br = bi = 0;
                k = 0;
            }

            if ((i & 1023) == 1023)
            {
                var m = Math.Sqrt((cr * cr) + (ci * ci));
                cr /= m;
                ci /= m;
            }
        }

        return blocks == 0 ? 0 : sum / blocks;
    }

    private void Measure(float[] x, long from, List<Pactor3Burst> bursts, int depth)
    {
        // Grid phase: the 120 Hz comb (tone positions −2…19) that holds the most power.
        const int Lo = -2, Hi = 19;
        double[] Powers(double phase) => [.. Enumerable.Range(Lo, Hi - Lo + 1).Select(k => TonePower(x, Pactor3Protocol.ToneOffsetHz(k) + phase))];
        var best = double.NegativeInfinity;
        var phase = 0.0;
        for (var ph = -60.0; ph < 60; ph += 4)
        {
            var s = Powers(ph).Sum();
            if (s > best)
            {
                best = s;
                phase = ph;
            }
        }

        foreach (var step in new[] { 2.0, 1.0, 0.5 })
        {
            var centre = phase;
            foreach (var ph in new[] { centre - step, centre + step })
            {
                var s = Powers(ph).Sum();
                if (s > best)
                {
                    best = s;
                    phase = ph;
                }
            }
        }

        var p = Powers(phase);
        var noiseTone = Math.Max(_raw.Floor * PowerBlock * _symbol, 1e-30);

        // Which speed level's tone set, at which whole-tone shift, fits the grid: each position is
        // on or off against the noise, and the set that agrees with the most positions wins (at most
        // two may disagree), provided its tones are clearly above the noise on average.
        // Strong tones spill into the next positions (PSK sidelobes; a gap between two used tones gets
        // both, about −10 dB): "on" also means within 6 dB of the strongest.
        var strongest = p.OrderDescending().Take(2).Average();
        var threshold = Math.Max(OnRatio * noiseTone, 0.25 * strongest);
        var on = p.Select(v => v > threshold).ToArray();
        var matches = -1;
        var fit = 0.0;
        var level = 0;
        var shift = 0;
        foreach (var s in new[] { 0, -1, 1 })
        {
            foreach (var l in new[] { 1, 2, 3, 5, 6 })
            {
                var set = Pactor3Protocol.ToneSets[l];
                var m = 0;
                var missing = 0;
                double onSum = 0, offMax = noiseTone;
                for (var k = Lo; k <= Hi; k++)
                {
                    var used = set.Contains(k - s);
                    m += used == on[k - Lo] ? 1 : 0;
                    missing += used && !on[k - Lo] ? 1 : 0;
                    if (used)
                    {
                        onSum += p[k - Lo];
                    }
                    else
                    {
                        offMax = Math.Max(offMax, p[k - Lo]);
                    }
                }

                // Every tone of the set is sent: one missing means some other signal (a lone carrier
                // on a header tone fits SL1 otherwise). Of 14 or more tones, one may sit in a fade.
                if (missing > (set.Length >= 14 ? 1 : 0))
                {
                    continue;
                }

                var f = onSum / set.Length / offMax;
                if (m > matches || (m == matches && f > fit))
                {
                    (matches, fit, level, shift) = (m, f, l, s);
                }
            }
        }

        if (matches < Hi - Lo + 1 - 2 || fit < 2)
        {
            return;
        }

        var offset = phase + (shift * Pactor3Protocol.ToneSpacingHz);
        var tones = Pactor3Protocol.ToneSets[level];
        var snr = 10 * Math.Log10(tones.Average(k => p[k + shift - Lo]) / noiseTone);

        var (sym, timing) = Symbols(x, tones, offset);
        var extent = Extent(sym, tones);
        if (extent is not var (first, last))
        {
            return;
        }

        // A control signal and the next packet run together when the gap between them is short:
        // split where the header tones (in every packet and control signal) fall to the noise.
        if (depth < 3 && Gap(sym, tones, timing, first, last) is { } cut)
        {
            Measure(x[..(2 * cut)], from, bursts, depth + 1);
            Measure(x[(2 * cut)..], from + cut, bursts, depth + 1);
            return;
        }

        // The comb gives the offset to some tens of hertz; the header tones' phase changes give it to a hertz.
        var refined = Refine(x, offset, timing, first, last);
        if (Math.Abs(refined - offset) > 0.3)
        {
            offset = refined;
            (sym, timing) = Symbols(x, tones, offset);
            if (Extent(sym, tones) is not var (f2, l2))
            {
                return;
            }

            (first, last) = (f2, l2);
        }

        var startSample = from + timing - _filter + 1 - ((_symbol - _filter) / 2) + (first * _symbol);
        var lengthSamples = (long)(last - first + 1) * _symbol;
        if (level == 1 && last - first + 1 <= MaxControlSymbols)
        {
            Add(new Pactor3Burst(startSample, lengthSamples, Pactor3BurstKind.Control, 0, "DBPSK", offset, snr, null, 0, null, 0, 0));
            return;
        }

        var header = MatchHeader(sym, first, last);
        var dataFrom = first + 1 + (header?.Layout.Symbols ?? 32);
        var modulation = Modulation(sym, tones, dataFrom, last);
        if (level == 3 && modulation == "DQPSK")
        {
            level = 4;
        }
        else if ((level is 1 or 2 && modulation == "DQPSK") || (level is 5 or 6 && modulation == "DBPSK"))
        {
            // SL1 and SL2 are DBPSK only, SL5 and SL6 DQPSK only: this is something else on the same tones.
            modulation = "?";
        }

        var constant = header is { } h ? ConstantHeaders(sym, tones, h.Reference, h.Layout) : (0, 0);
        Add(new Pactor3Burst(startSample, lengthSamples, Pactor3BurstKind.Packet, level, modulation, offset, snr,
            header?.Index, header?.Errors ?? 0, header?.Layout, constant.Item1, constant.Item2));

        void Add(Pactor3Burst burst)
        {
            LastSnrDb = burst.ToneSnrDb;
            bursts.Add(burst);
        }
    }

    /// <summary>
    /// The sample (in the analysed span) at the middle of a gap of at least two symbols inside the
    /// burst where the power of all its tones, summed over three symbols, is under twice the noise's;
    /// with at least five symbols of signal either side.
    /// </summary>
    private int? Gap(Dictionary<int, (double Re, double Im)[]> sym, int[] tones, int timing, int first, int last)
    {
        var count = sym[tones[0]].Length;
        var power = new double[count];
        foreach (var s in sym.Values)
        {
            for (var n = 0; n < count; n++)
            {
                power[n] += (s[n].Re * s[n].Re) + (s[n].Im * s[n].Im);
            }
        }

        double P(int n) => n < 0 || n >= count ? 0 : power[n];
        var threshold = 2 * 3 * tones.Length * _raw.Floor * _filter;
        var run = 0;
        for (var n = first + 5; n <= last - 5; n++)
        {
            var low = P(n - 1) + P(n) + P(n + 1) < threshold;
            run = low ? run + 1 : 0;
            if (run >= 2 && !(P(n) + P(n + 1) + P(n + 2) < threshold))
            {
                var middle = n - (run / 2);
                return timing + (middle * _symbol) - (_filter / 2);
            }
        }

        return null;
    }

    /// <summary>
    /// Each tone's symbols: the signal mixed down and summed over 1/120 s (the filter's nulls fall
    /// on the neighbouring tones), sampled every 10 ms at the timing with the most power.
    /// </summary>
    private (Dictionary<int, (double Re, double Im)[]> Symbols, int Timing) Symbols(float[] x, int[] tones, double offset)
    {
        var count = x.Length / 2;
        var z = tones.ToDictionary(t => t, t => Boxcar(x, Pactor3Protocol.ToneOffsetHz(t) + offset));
        var timing = _filter - 1;
        var bestTiming = double.NegativeInfinity;
        for (var tau = _filter - 1; tau < _filter - 1 + _symbol; tau++)
        {
            double m = 0;
            foreach (var zt in z.Values)
            {
                for (var t = tau; t < count; t += _symbol)
                {
                    m += Math.Sqrt((zt[t].Re * zt[t].Re) + (zt[t].Im * zt[t].Im));
                }
            }

            if (m > bestTiming)
            {
                bestTiming = m;
                timing = tau;
            }
        }

        var symbols = ((count - 1 - timing) / _symbol) + 1;
        var sym = tones.ToDictionary(t => t, t =>
        {
            var s = new (double Re, double Im)[symbols];
            for (var n = 0; n < symbols; n++)
            {
                s[n] = z[t][timing + (n * _symbol)];
            }

            return s;
        });
        return (sym, timing);
    }

    /// <summary>First and last symbol with the burst's power in them.</summary>
    private static (int First, int Last)? Extent(Dictionary<int, (double Re, double Im)[]> sym, int[] tones)
    {
        var symbols = sym[tones[0]].Length;
        var power = new double[symbols];
        foreach (var s in sym.Values)
        {
            for (var n = 0; n < symbols; n++)
            {
                power[n] += (s[n].Re * s[n].Re) + (s[n].Im * s[n].Im);
            }
        }

        var typical = power.OrderBy(v => v).ElementAt(symbols * 3 / 4);
        var first = Array.FindIndex(power, v => v > 0.4 * typical);
        var last = Array.FindLastIndex(power, v => v > 0.4 * typical);
        return first < 0 || last - first < 4 ? null : (first, last);
    }

    /// <summary>
    /// The offset from the rotation the header tones' phase changes share (DBPSK at the start of
    /// every packet and control signal: their square lines up, ±25 Hz), the 50 Hz ambiguity
    /// settled by which candidate passes the most power.
    /// </summary>
    private double Refine(float[] x, double offset, int timing, int first, int last)
    {
        int[] header = [Pactor3Protocol.HeaderToneA, Pactor3Protocol.HeaderToneB];
        var end = Math.Min(last, first + 32);
        double qr = 0, qi = 0;
        foreach (var tone in header)
        {
            var z = Boxcar(x, Pactor3Protocol.ToneOffsetHz(tone) + offset);
            for (var n = first + 1; n <= end; n++)
            {
                var (ar, ai) = z[timing + (n * _symbol)];
                var (br, bi) = z[timing + ((n - 1) * _symbol)];
                double dr = (ar * br) + (ai * bi), di = (ai * br) - (ar * bi);
                var mag = Math.Sqrt((dr * dr) + (di * di)) + 1e-30;
                (dr, di) = (dr / mag, di / mag);
                qr += (dr * dr) - (di * di);
                qi += 2 * dr * di;
            }
        }

        var delta = Math.Atan2(qi, qr) / 2 * Pactor3Protocol.SymbolRate / (2 * Math.PI);
        var best = offset + delta;
        var bestPower = double.NegativeInfinity;
        foreach (var k in new[] { 0, -1, 1 })
        {
            // Off by 50 Hz the filter passes less of its own tone and, where there are neighbours,
            // part of one 70 Hz away; the phase changes then stop being two-valued.
            var candidate = offset + delta + (k * Pactor3Protocol.SymbolRate / 2);
            double power = 0, cr = 0, ci = 0;
            var changes = 0;
            foreach (var tone in header)
            {
                var z = Boxcar(x, Pactor3Protocol.ToneOffsetHz(tone) + candidate);
                for (var n = first; n <= end; n++)
                {
                    var (ar, ai) = z[timing + (n * _symbol)];
                    power += (ar * ar) + (ai * ai);
                    if (n > first)
                    {
                        var (br, bi) = z[timing + ((n - 1) * _symbol)];
                        double dr = (ar * br) + (ai * bi), di = (ai * br) - (ar * bi);
                        var mag = Math.Sqrt((dr * dr) + (di * di)) + 1e-30;
                        (dr, di) = (dr / mag, di / mag);
                        cr += (dr * dr) - (di * di);
                        ci += 2 * dr * di;
                        changes++;
                    }
                }
            }

            var coherence = Math.Sqrt((cr * cr) + (ci * ci)) / Math.Max(1, changes);
            power *= coherence * coherence;
            if (power > bestPower)
            {
                bestPower = power;
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>Running sum over 1/120 s of the signal mixed down from <paramref name="hz"/>.</summary>
    private (double Re, double Im)[] Boxcar(float[] x, double hz)
    {
        var count = x.Length / 2;
        var y = new (double Re, double Im)[count];
        var w = -2 * Math.PI * hz / _rate;
        double cr = 1, ci = 0, sr = Math.Cos(w), si = Math.Sin(w);
        var mr = new double[count];
        var mi = new double[count];
        double ar = 0, ai = 0;
        for (var i = 0; i < count; i++)
        {
            mr[i] = (x[2 * i] * cr) - (x[(2 * i) + 1] * ci);
            mi[i] = (x[2 * i] * ci) + (x[(2 * i) + 1] * cr);
            (cr, ci) = ((cr * sr) - (ci * si), (cr * si) + (ci * sr));
            ar += mr[i];
            ai += mi[i];
            if (i >= _filter)
            {
                ar -= mr[i - _filter];
                ai -= mi[i - _filter];
            }

            y[i] = (ar, ai);
        }

        return y;
    }

    /// <summary>Soft "phase changed" values (positive = changed) of symbols first+1 … first+n on one tone.</summary>
    private static double[] Changes((double Re, double Im)[] s, int first, int n)
    {
        var d = new (double Re, double Im)[n];
        double qr = 0, qi = 0;
        for (var i = 0; i < n; i++)
        {
            var k = first + 1 + i;
            if (k >= s.Length)
            {
                break;
            }

            var (ar, ai) = s[k];
            var (br, bi) = s[k - 1];
            d[i] = ((ar * br) + (ai * bi), (ai * br) - (ar * bi));
            var mag = Math.Sqrt((d[i].Re * d[i].Re) + (d[i].Im * d[i].Im)) + 1e-30;
            var (ur, ui) = (d[i].Re / mag, d[i].Im / mag);
            qr += (ur * ur) - (ui * ui);
            qi += 2 * ur * ui;
        }

        // Remove the rotation a residual frequency error leaves on every symbol (sign is the polarity question).
        var theta = Math.Atan2(qi, qr) / 2;
        double c = Math.Cos(theta), sn = Math.Sin(theta);
        var scale = d.Average(v => Math.Sqrt((v.Re * v.Re) + (v.Im * v.Im))) + 1e-30;
        return [.. d.Select(v => -((v.Re * c) + (v.Im * sn)) / scale)];
    }

    private (int Index, int Errors, Pactor3HeaderLayout Layout, int Reference)? MatchHeader(
        Dictionary<int, (double Re, double Im)[]> sym, int first, int last)
    {
        (int Index, int Errors, double Score, Pactor3HeaderLayout Layout, int Reference)? best = null;
        IReadOnlyList<Pactor3HeaderLayout> layouts = Layout is { } locked ? [locked] : Pactor3HeaderLayout.All;
        var soft = new double[32];
        // The phase reference is the first symbol; a burst cut from a longer one may start a few early.
        foreach (var reference in new[] { first, first - 1, first + 1, first + 2, first + 3, first + 4, first + 5, first + 6 })
        {
            if (reference < 0 || reference + 33 > last + 1)
            {
                continue;
            }

            var a = Changes(sym[Pactor3Protocol.HeaderToneA], reference, 32);
            var b = Changes(sym[Pactor3Protocol.HeaderToneB], reference, 32);
            foreach (var layout in layouts)
            {
                for (var i = 0; i < 32; i++)
                {
                    soft[i] = layout.Soft(a, b, i);
                }

                for (var h = 0; h < Pactor3Protocol.VariableHeaders.Count; h++)
                {
                    var code = Pactor3Protocol.VariableHeaders[h];
                    var errors = 0;
                    double score = 0;
                    for (var i = 0; i < 32; i++)
                    {
                        var one = layout.Bit(code, i);
                        errors += (soft[i] > 0) == one ? 0 : 1;
                        score += one ? soft[i] : -soft[i];
                    }

                    if (best is not { } bb || errors < bb.Errors || (errors == bb.Errors && score > bb.Score))
                    {
                        best = (h, errors, score, layout, reference);
                    }
                }
            }
        }

        if (best is not { } m || m.Errors > MaxHeaderErrors)
        {
            return null;
        }

        _layoutHits[m.Layout] = _layoutHits.GetValueOrDefault(m.Layout) + 1;
        if (Layout is null && _layoutHits[m.Layout] >= LockAfter)
        {
            Layout = m.Layout;
        }

        return (m.Index, m.Errors, m.Layout, m.Reference);
    }

    /// <summary>How many of the other tones carry one of the published constant headers (at most 1 bit wrong).</summary>
    private static (int Matched, int Tones) ConstantHeaders(Dictionary<int, (double Re, double Im)[]> sym, int[] tones, int reference, Pactor3HeaderLayout layout)
    {
        var matched = 0;
        var others = 0;
        foreach (var tone in tones.Where(t => t is not Pactor3Protocol.HeaderToneA and not Pactor3Protocol.HeaderToneB))
        {
            others++;
            var c = Changes(sym[tone], reference, 16);
            foreach (var code in Pactor3Protocol.ConstantHeaders)
            {
                var errors = 0;
                for (var i = 0; i < 16; i++)
                {
                    errors += ((c[i] > 0) == layout.ChangeIsOne) == layout.Bit(code, i) ? 0 : 1;
                }

                if (errors <= 1)
                {
                    matched++;
                    break;
                }
            }
        }

        return (matched, others);
    }

    /// <summary>
    /// DBPSK or DQPSK from the phase changes between symbols: their square or fourth power lines up.
    /// Each change counts by its strength, so a tone in a fade (random phase, little power) barely
    /// dilutes the others.
    /// </summary>
    private static string Modulation(Dictionary<int, (double Re, double Im)[]> sym, int[] tones, int from, int last)
    {
        double r2 = 0, i2 = 0, r4 = 0, i4 = 0, weight = 0;
        var n = 0;
        foreach (var tone in tones)
        {
            var s = sym[tone];
            for (var k = Math.Max(1, from); k <= last && k < s.Length; k++)
            {
                var (ar, ai) = s[k];
                var (br, bi) = s[k - 1];
                double dr = (ar * br) + (ai * bi), di = (ai * br) - (ar * bi);
                var mag = Math.Sqrt((dr * dr) + (di * di)) + 1e-30;
                (dr, di) = (dr / mag, di / mag);
                double sr = (dr * dr) - (di * di), si = 2 * dr * di;
                r2 += mag * sr;
                i2 += mag * si;
                r4 += mag * ((sr * sr) - (si * si));
                i4 += mag * 2 * sr * si;
                weight += mag;
                n++;
            }
        }

        if (n < 20)
        {
            return "?";
        }

        var m2 = Math.Sqrt((r2 * r2) + (i2 * i2)) / weight;
        var m4 = Math.Sqrt((r4 * r4) + (i4 * i4)) / weight;
        return m2 >= 0.5 ? "DBPSK" : m4 >= 0.4 ? "DQPSK" : "?";
    }

    /// <summary>Mean power over a window, against a noise floor that falls fast, rises slowly and is held through bursts.</summary>
    private sealed class Meter(int window)
    {
        private readonly float[] _values = new float[window];
        private double _sum;
        private int _at;

        public int Window => window;

        public double Mean { get; private set; }

        public double Floor { get; private set; } = double.NaN;

        public double Ratio => Mean / Math.Max(Floor, 1e-30);

        public void Add(double p)
        {
            _sum += p - _values[_at];
            _values[_at] = (float)p;
            _at = (_at + 1) % _values.Length;
            Mean = Math.Max(0, _sum / _values.Length);
        }

        public void WarmUp(bool started) =>
            Floor = !started ? double.NaN : double.IsNaN(Floor) ? Mean : (0.9 * Floor) + (0.1 * Mean);

        /// <summary>Rises over about half a second, so the tails of bursts in short gaps barely lift it.</summary>
        public void Track() => Floor += (Mean < Floor ? 0.01 : 0.0003) * (Mean - Floor);
    }

    /// <summary>Complex FIR low-pass; returns the output power.</summary>
    private sealed class BandFilter(float[] taps)
    {
        private readonly float[] _re = new float[2 * taps.Length];
        private readonly float[] _im = new float[2 * taps.Length];
        private int _at;

        public double Power(float re, float im)
        {
            _re[_at] = _re[_at + taps.Length] = re;
            _im[_at] = _im[_at + taps.Length] = im;
            _at = (_at + 1) % taps.Length;
            double yr = 0, yi = 0;
            for (var k = 0; k < taps.Length; k++)
            {
                yr += taps[k] * _re[_at + k];
                yi += taps[k] * _im[_at + k];
            }

            return (yr * yr) + (yi * yi);
        }
    }

    /// <summary>One tone mixed down and summed over 4 ms (±125 Hz, wide enough for ±100 Hz of tuning error); returns the power.</summary>
    private sealed class ToneFilter
    {
        private readonly double _sr;
        private readonly double _si;
        private readonly double[] _re;
        private readonly double[] _im;
        private double _cr = 1;
        private double _ci;
        private double _ar;
        private double _ai;
        private int _at;
        private int _count;

        public ToneFilter(double rate, double hz)
        {
            var w = -2 * Math.PI * hz / rate;
            (_sr, _si) = (Math.Cos(w), Math.Sin(w));
            var length = Math.Max(1, (int)Math.Round(rate / 250));
            _re = new double[length];
            _im = new double[length];
        }

        public double Power(float re, float im)
        {
            double mr = (re * _cr) - (im * _ci), mi = (re * _ci) + (im * _cr);
            (_cr, _ci) = ((_cr * _sr) - (_ci * _si), (_cr * _si) + (_ci * _sr));
            if (++_count == 4096)
            {
                var m = Math.Sqrt((_cr * _cr) + (_ci * _ci));
                (_cr, _ci, _count) = (_cr / m, _ci / m, 0);
            }

            _ar += mr - _re[_at];
            _ai += mi - _im[_at];
            _re[_at] = mr;
            _im[_at] = mi;
            _at = (_at + 1) % _re.Length;
            return ((_ar * _ar) + (_ai * _ai)) / _re.Length;
        }
    }
}
