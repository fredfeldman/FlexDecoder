using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// Channel I/Q to matched-filtered baseband at 9600 Hz (4 samples per 2400 Bd symbol): a rational
/// resampler when the channel runs at another rate, then a root-raised-cosine filter (β = 0.2).
/// </summary>
internal sealed class SerialToneFrontEnd
{
    public const double Rate = 9600;

    private readonly RationalResampler? _resampler;
    private readonly ComplexFirDecimator _matched = new(FirDesign.RootRaisedCosine(4, Stanag4285.RollOff, 8), 1);

    public SerialToneFrontEnd(double sampleRate)
    {
        var rate = (int)Math.Round(sampleRate);
        const int target = (int)Rate;
        if (rate != target)
        {
            var g = (int)BigInteger.GreatestCommonDivisor(rate, target);
            _resampler = new RationalResampler(target / g, rate / g, sampleRate, 1500);
        }
    }

    public Complex[] Process(ReadOnlySpan<float> iq)
    {
        var resampled = _resampler is null ? iq.ToArray() : _resampler.Process(iq);
        var filtered = new float[resampled.Length];
        _matched.Process(resampled, filtered);
        var samples = new Complex[filtered.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = new Complex(filtered[2 * i], filtered[(2 * i) + 1]);
        }

        return samples;
    }
}
