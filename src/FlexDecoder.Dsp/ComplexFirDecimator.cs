using System.Numerics;
using System.Runtime.InteropServices;

namespace FlexDecoder.Dsp;

/// <summary>
/// Filters interleaved I/Q with a real FIR and keeps every Nth output. Only the kept outputs
/// are computed. History carries across calls, so block boundaries do not matter.
/// </summary>
public sealed class ComplexFirDecimator
{
    private readonly float[] _taps;
    private readonly float[] _historyRe;
    private readonly float[] _historyIm;
    private int _historyPos;
    private int _phase;

    public ComplexFirDecimator(float[] taps, int decimation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(decimation, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(taps.Length, 1);

        // Reversed so the dot product walks history oldest-to-newest.
        _taps = [.. taps.Reverse()];
        Decimation = decimation;

        // Double-length ring buffers: each sample is written twice, so a contiguous window
        // of the last Taps samples always exists without wrapping.
        _historyRe = new float[taps.Length * 2];
        _historyIm = new float[taps.Length * 2];
    }

    public int Decimation { get; }

    public int TapCount => _taps.Length;

    /// <summary>How many output pairs <see cref="Process"/> will produce for this many input pairs.</summary>
    public int OutputCountFor(int inputPairs) => (_phase + inputPairs) / Decimation;

    /// <summary>
    /// Processes interleaved I/Q pairs. Returns the number of output pairs written to
    /// <paramref name="output"/> (interleaved).
    /// </summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        var n = _taps.Length;
        var written = 0;
        for (var i = 0; i + 1 < input.Length; i += 2)
        {
            _historyRe[_historyPos] = _historyRe[_historyPos + n] = input[i];
            _historyIm[_historyPos] = _historyIm[_historyPos + n] = input[i + 1];
            _historyPos = _historyPos + 1 == n ? 0 : _historyPos + 1;

            if (++_phase < Decimation)
            {
                continue;
            }

            _phase = 0;
            var re = _historyRe.AsSpan(_historyPos, n);
            var im = _historyIm.AsSpan(_historyPos, n);
            var (accRe, accIm) = Filter(re, im);
            output[2 * written] = accRe;
            output[(2 * written) + 1] = accIm;
            written++;
        }

        return written;
    }

    private (float Re, float Im) Filter(ReadOnlySpan<float> re, ReadOnlySpan<float> im)
    {
        var taps = MemoryMarshal.Cast<float, Vector<float>>(_taps);
        var vectorsRe = MemoryMarshal.Cast<float, Vector<float>>(re);
        var vectorsIm = MemoryMarshal.Cast<float, Vector<float>>(im);
        var sumRe = Vector<float>.Zero;
        var sumIm = Vector<float>.Zero;
        for (var k = 0; k < taps.Length; k++)
        {
            sumRe += vectorsRe[k] * taps[k];
            sumIm += vectorsIm[k] * taps[k];
        }

        var (accRe, accIm) = (Vector.Sum(sumRe), Vector.Sum(sumIm));
        for (var k = taps.Length * Vector<float>.Count; k < _taps.Length; k++)
        {
            accRe += re[k] * _taps[k];
            accIm += im[k] * _taps[k];
        }

        return (accRe, accIm);
    }
}
