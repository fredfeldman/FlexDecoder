using System.Numerics;

namespace FlexDecoder.Modes.Tones.Cw;

/// <summary>What a stretch of the signal was read as.</summary>
internal enum CwElement
{
    Dot,
    Dash,
    ElementGap,
    CharacterGap,
    WordGap,
}

/// <summary>One mark or gap: frames <paramref name="Start"/> up to <paramref name="End"/>.</summary>
/// <param name="Evidence">Log likelihood that the carrier was on rather than off over the frames.</param>
internal readonly record struct CwSegment(CwElement Element, int Start, int End, double Evidence)
{
    public bool Mark => Element is CwElement.Dot or CwElement.Dash;
}

/// <summary>
/// Reads the keying of one carrier at an assumed speed: the most likely sequence of dots,
/// dashes and gaps, given each frame's likelihood of carrier against noise and how long each
/// element usually lasts. Whole elements are weighed, not single frames, so a dash with a hole in
/// it stays a dash, and a noise spike shorter than a dot stays noise.
/// </summary>
internal sealed class CwTiming
{
    /// <summary>ln of the usual spread of an element's length, by hand or by keyer.</summary>
    private const double MarkSpread = 0.2;
    private const double GapSpread = 0.27;
    private const double CharacterSpread = 0.3;

    /// <summary>Beyond this many dots a gap is as likely as any longer one.</summary>
    private const double LongGap = 7;

    private readonly (CwElement Element, int Min, int Max, double[] Log)[] _marks;
    private readonly (CwElement Element, int Min, int Max, double[] Log)[] _gaps;
    private readonly double _longGapLog;
    private readonly int _longGap;
    private readonly double[] _window;

    /// <param name="dotFrames">Dot length in frames.</param>
    public CwTiming(double dotFrames)
    {
        DotFrames = dotFrames;
        _marks =
        [
            Durations(CwElement.Dot, 1, MarkSpread, 0.4, 1.9, 0.55),
            Durations(CwElement.Dash, 3, MarkSpread, 1.6, 5.5, 0.45),
        ];
        _gaps =
        [
            Durations(CwElement.ElementGap, 1, GapSpread, 0.4, 2.1, 0.6),
            Durations(CwElement.CharacterGap, 3, CharacterSpread, 1.7, 5.2, 0.32),
            Durations(CwElement.WordGap, LongGap, CharacterSpread, 4, LongGap, 0.08),
        ];
        _longGap = _gaps[2].Max;
        _longGapLog = _gaps[2].Log[^1];

        // Matched to a dot, but with soft edges so a neighbouring signal stays out.
        var half = Math.Max(0, (int)Math.Round(0.4 * dotFrames));
        _window = [.. Enumerable.Range(-half, (2 * half) + 1).Select(k => 0.5 + (0.5 * Math.Cos(Math.PI * k / (half + 1))))];
        var sum = _window.Sum();
        IntegrationFrames = sum * sum / _window.Sum(w => w * w);
        for (var i = 0; i < _window.Length; i++)
        {
            _window[i] /= sum;
        }
    }

    public double DotFrames { get; }

    /// <summary>Frames of noise the window averages: noise power falls by this.</summary>
    public double IntegrationFrames { get; }

    private (CwElement Element, int Min, int Max, double[] Log) Durations(CwElement element, double dots, double spread, double min, double max, double prior)
    {
        var first = Math.Max(1, (int)Math.Round(min * DotFrames));
        var last = Math.Max(first, (int)Math.Round(max * DotFrames));
        var log = new double[last - first + 1];
        for (var d = first; d <= last; d++)
        {
            var x = Math.Log(d / (dots * DotFrames)) / spread;
            log[d - first] = Math.Log(prior) - (0.5 * x * x) - Math.Log(d * spread * Math.Sqrt(2 * Math.PI));
        }

        return (element, first, last, log);
    }

    /// <summary>Magnitudes of the signal averaged over about a dot, at every <paramref name="step"/>th frame.</summary>
    public double[] Smooth(ReadOnlySpan<Complex> frames, int step = 1)
    {
        var half = _window.Length / 2;
        var result = new double[(frames.Length + step - 1) / step];
        for (var j = 0; j < result.Length; j++)
        {
            var i = j * step;
            double re = 0, im = 0;
            for (var k = Math.Max(-half, -i); k <= half && i + k < frames.Length; k++)
            {
                re += frames[i + k].Real * _window[k + half];
                im += frames[i + k].Imaginary * _window[k + half];
            }

            result[j] = Math.Sqrt((re * re) + (im * im));
        }

        return result;
    }

    /// <summary>
    /// The most likely elements of <paramref name="likelihood"/> (per frame, log of carrier
    /// against noise), from and to a gap or an unfinished element, and how likely that reading is
    /// against no carrier at all.
    /// </summary>
    public double Read(ReadOnlySpan<double> likelihood, List<CwSegment>? segments = null)
    {
        var n = likelihood.Length;
        var sum = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            sum[i + 1] = sum[i] + likelihood[i];
        }

        // Best reading in which a mark (or a gap) ends at each frame boundary, and what ended there.
        var mark = new double[n + 1];
        var gap = new double[n + 1];
        var markFrom = new (int Start, CwElement Element)[n + 1];
        var gapFrom = new (int Start, CwElement Element)[n + 1];
        Array.Fill(mark, double.NegativeInfinity);
        Array.Fill(gap, double.NegativeInfinity);
        gap[0] = 0;
        gapFrom[0] = (-1, CwElement.WordGap);
        var longBest = double.NegativeInfinity;
        var longStart = 0;
        for (var end = 1; end <= n; end++)
        {
            foreach (var (element, min, max, log) in _marks)
            {
                for (var d = min; d <= max && d <= end; d++)
                {
                    var score = gap[end - d] + sum[end] - sum[end - d] + log[d - min];
                    if (score > mark[end])
                    {
                        mark[end] = score;
                        markFrom[end] = (end - d, element);
                    }
                }
            }

            foreach (var (element, min, max, log) in _gaps)
            {
                for (var d = min; d <= max && d <= end; d++)
                {
                    var score = mark[end - d] + log[d - min];
                    if (score > gap[end])
                    {
                        gap[end] = score;
                        gapFrom[end] = (end - d, element);
                    }
                }
            }

            if (end > _longGap && mark[end - _longGap - 1] > longBest)
            {
                longBest = mark[end - _longGap - 1];
                longStart = end - _longGap - 1;
            }

            if (longBest + _longGapLog > gap[end])
            {
                gap[end] = longBest + _longGapLog;
                gapFrom[end] = (longStart, CwElement.WordGap);
            }

            // Silence from the start on.
            if (gap[end] < 0)
            {
                gap[end] = 0;
                gapFrom[end] = (-1, CwElement.WordGap);
            }
        }

        // The last element is usually unfinished: a gap is whatever followed the best mark.
        var best = gap[n];
        var at = n;
        var inMark = false;
        for (var a = Math.Max(0, n - _gaps[2].Max); a <= n; a++)
        {
            if (mark[a] + _gaps[0].Log.Max() > best)
            {
                best = mark[a] + _gaps[0].Log.Max();
                at = a;
                inMark = true;
            }
        }

        if (segments is not null)
        {
            segments.Clear();
            while (at > 0)
            {
                var (start, element) = inMark ? markFrom[at] : gapFrom[at];
                if (start < 0)
                {
                    break;
                }

                segments.Add(new CwSegment(element, start, at, sum[at] - sum[start]));
                at = start;
                inMark = !inMark;
            }

            segments.Reverse();
        }

        return best;
    }
}
