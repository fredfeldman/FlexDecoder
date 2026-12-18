using System.Numerics;

namespace FlexDecoder.Modes.Ale;

/// <summary>
/// Measures the eight 2G ALE tones in complex baseband I/Q centred on the middle of the
/// ALE band (dial + <see cref="AleSignal.BandCentreHz"/>). A sliding DFT over one symbol
/// (8 ms) gives every tone's energy at every sample; the caller samples it at the timing
/// phases it is tracking.
/// </summary>
internal sealed class AleToneDemodulator
{
    private readonly int _n;
    private readonly Complex[] _rotation;
    private readonly Complex[] _bins = new Complex[AleSignal.ToneCount];
    private readonly Complex[] _history;
    private int _historyIndex;
    private long _samplesSinceRefresh;

    public AleToneDemodulator(double sampleRate)
    {
        var n = sampleRate * AleSignal.SymbolSeconds;
        if (Math.Abs(n - Math.Round(n)) > 1e-9 || n < 16)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate),
                $"The ALE demodulator needs a whole number of samples per 8 ms symbol; {sampleRate} Hz gives {n:F2}.");
        }

        SampleRate = sampleRate;
        _n = (int)Math.Round(n);
        _history = new Complex[_n];
        _rotation = new Complex[AleSignal.ToneCount];
        for (var k = 0; k < AleSignal.ToneCount; k++)
        {
            var hz = AleSignal.ToneHz(k) - AleSignal.BandCentreHz;
            _rotation[k] = Complex.FromPolarCoordinates(1, 2 * Math.PI * hz / sampleRate);
        }
    }

    public double SampleRate { get; }

    /// <summary>Samples per symbol.</summary>
    public int SymbolSamples => _n;

    /// <summary>Adds one I/Q sample; afterwards <see cref="ToneEnergy"/> covers the last symbol length.</summary>
    public void Push(float i, float q)
    {
        var x = new Complex(i, q);
        var oldest = _history[_historyIndex];
        _history[_historyIndex] = x;
        _historyIndex = (_historyIndex + 1) % _n;

        // Sliding DFT: S[n] = (S[n-1] - x[n-N] + x[n]) * e^{jw}. Tones sit on exact bins, so this is exact.
        for (var k = 0; k < _bins.Length; k++)
        {
            _bins[k] = (_bins[k] - oldest + x) * _rotation[k];
        }

        // Recompute from scratch now and then so rounding errors cannot build up.
        if (++_samplesSinceRefresh >= 64 * _n)
        {
            _samplesSinceRefresh = 0;
            Refresh();
        }
    }

    /// <summary>Energy of tone <paramref name="k"/> (0 = 750 Hz … 7 = 2500 Hz) over the last symbol.</summary>
    public double ToneEnergy(int k) => (_bins[k].Real * _bins[k].Real) + (_bins[k].Imaginary * _bins[k].Imaginary);

    /// <summary>The strongest tone over the last symbol.</summary>
    public int Decide()
    {
        var best = 0;
        var bestEnergy = -1.0;
        for (var k = 0; k < _bins.Length; k++)
        {
            var e = ToneEnergy(k);
            if (e > bestEnergy)
            {
                bestEnergy = e;
                best = k;
            }
        }

        return best;
    }

    private void Refresh()
    {
        for (var k = 0; k < _bins.Length; k++)
        {
            // Same sum the sliding form keeps: the newest sample times e^{jw}, the oldest times e^{jwN}.
            var sum = Complex.Zero;
            var w = Complex.One;
            for (var m = _n - 1; m >= 0; m--)
            {
                w *= _rotation[k];
                sum += _history[(_historyIndex + m) % _n] * w;
            }

            _bins[k] = sum;
        }
    }
}
