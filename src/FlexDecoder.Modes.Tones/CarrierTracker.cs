namespace FlexDecoder.Modes.Tones;

/// <summary>
/// Follows one carrier's frequency to a small fraction of a hertz: the signal is mixed down at the
/// current estimate and summed over 50 ms blocks, and the phase turned between successive blocks
/// gives the frequency left over (unambiguous within ±10 Hz). A frequency-locked loop keeps the
/// mixer on the carrier as it drifts. Each block's reading counts by its strength, so the blocks a
/// fade has left to the noise barely move the result.
/// </summary>
internal sealed class CarrierTracker
{
    private const double BlockSeconds = 0.05;

    /// <summary>Share of each block's frequency error the mixer is moved by.</summary>
    private const double LoopGain = 0.2;

    private readonly double _rate;
    private readonly int _block;
    private readonly List<(double Seconds, double Hz)> _means = [];
    private double _hz;
    private double _hzBefore;
    private double _cos = 1;
    private double _sin;
    private double _sumRe;
    private double _sumIm;
    private int _inBlock;
    private (double Re, double Im)? _previous;
    private long _samples;
    private double _secondWeight;
    private double _secondSum;
    private int _secondBlocks;

    /// <param name="sampleRate">Complex samples per second.</param>
    /// <param name="startHz">Where the carrier is thought to be, Hz from 0 (within a few hertz).</param>
    public CarrierTracker(double sampleRate, double startHz)
    {
        _rate = sampleRate;
        _block = Math.Max(1, (int)Math.Round(sampleRate * BlockSeconds));
        _hz = _hzBefore = startHz;
    }

    /// <summary>One mean frequency per second tracked, Hz from 0, with seconds since the start.</summary>
    public IReadOnlyList<(double Seconds, double Hz)> Means => _means;

    public void Process(ReadOnlySpan<float> iq)
    {
        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            // x · e^(−jφ)
            double re = iq[i], im = iq[i + 1];
            _sumRe += (re * _cos) + (im * _sin);
            _sumIm += (im * _cos) - (re * _sin);
            var step = 2 * Math.PI * _hz / _rate;
            (_cos, _sin) = ((_cos * Math.Cos(step)) - (_sin * Math.Sin(step)), (_sin * Math.Cos(step)) + (_cos * Math.Sin(step)));
            _samples++;
            if (++_inBlock == _block)
            {
                EndBlock();
            }
        }
    }

    private void EndBlock()
    {
        var z = (_sumRe / _block, _sumIm / _block);
        _sumRe = _sumIm = 0;
        _inBlock = 0;
        var m = Math.Sqrt((_cos * _cos) + (_sin * _sin));
        (_cos, _sin) = (_cos / m, _sin / m);

        if (_previous is { } p)
        {
            // z · conj(previous): its angle is the phase the carrier gained on the mixer in one block.
            var dRe = (z.Item1 * p.Re) + (z.Item2 * p.Im);
            var dIm = (z.Item2 * p.Re) - (z.Item1 * p.Im);
            var weight = Math.Sqrt((dRe * dRe) + (dIm * dIm));

            // The two blocks were mixed at the mixer frequencies in force during each.
            var hz = ((_hzBefore + _hz) / 2) + (Math.Atan2(dIm, dRe) / (2 * Math.PI * BlockSeconds));
            _secondSum += weight * hz;
            _secondWeight += weight;
            _hzBefore = _hz;
            _hz += LoopGain * (hz - _hz);
        }

        _previous = z;
        var perSecond = (int)Math.Round(1 / BlockSeconds);
        if (++_secondBlocks == perSecond)
        {
            if (_secondWeight > 0)
            {
                _means.Add((_samples / _rate, _secondSum / _secondWeight));
            }

            _secondSum = _secondWeight = 0;
            _secondBlocks = 0;
        }
    }

    /// <summary>Mean frequency, drift (Hz per minute, from a straight-line fit; null under 20 s) and the spread of the per-second means.</summary>
    public (double Hz, double? DriftHzPerMinute, double SpreadHz)? Summary()
    {
        if (_means.Count == 0)
        {
            return null;
        }

        var mean = _means.Average(x => x.Hz);
        var spread = Math.Sqrt(_means.Average(x => (x.Hz - mean) * (x.Hz - mean)));
        double? drift = null;
        if (_means.Count >= 20)
        {
            var t0 = _means.Average(x => x.Seconds);
            var stt = _means.Sum(x => (x.Seconds - t0) * (x.Seconds - t0));
            var sth = _means.Sum(x => (x.Seconds - t0) * (x.Hz - mean));
            drift = stt > 0 ? 60 * sth / stt : null;
        }

        return (mean, drift, spread);
    }
}
