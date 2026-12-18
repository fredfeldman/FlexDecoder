namespace FlexDecoder.Dsp;

/// <summary>
/// Changes the rate of complex I/Q by <c>up / down</c> with a polyphase low-pass filter,
/// e.g. 12 kHz × 3/5 = 7.2 kHz, which is exactly 4 samples per 1800 Bd symbol.
/// Streaming: output does not depend on how the input is split into blocks.
/// </summary>
public sealed class RationalResampler
{
    private readonly int _up;
    private readonly int _down;
    private readonly float[][] _phases;   // _phases[p][j] = h[p + j*up], scaled by up
    private readonly int _tapsPerPhase;
    private readonly float[] _history;    // last _tapsPerPhase input pairs, doubled for contiguous reads
    private int _historyIndex;
    private long _inputCount;             // input pairs seen
    private long _nextOutput;             // index of the next output pair

    /// <param name="passbandHz">Highest frequency (either side of 0 Hz) to keep.</param>
    public RationalResampler(int up, int down, double inputRate, double passbandHz)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(up, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(down, 1);
        var outputRate = inputRate * up / down;
        var nyquist = Math.Min(inputRate, outputRate) / 2;
        if (passbandHz >= nyquist)
        {
            throw new ArgumentOutOfRangeException(nameof(passbandHz), $"Passband must be below {nyquist:F0} Hz.");
        }

        _up = up;
        _down = down;
        InputRate = inputRate;
        OutputRate = outputRate;

        // Designed at the upsampled rate; stopband reached at the lower Nyquist so nothing aliases.
        var highRate = inputRate * up;
        var taps = FirDesign.LowPass(
            FirDesign.TapsForTransition((nyquist - passbandHz) / highRate),
            ((passbandHz + nyquist) / 2) / highRate);

        _tapsPerPhase = (taps.Length + up - 1) / up;
        _phases = new float[up][];
        for (var p = 0; p < up; p++)
        {
            _phases[p] = new float[_tapsPerPhase];
            for (var j = 0; j < _tapsPerPhase; j++)
            {
                var i = p + (j * up);
                _phases[p][j] = i < taps.Length ? taps[i] * up : 0f;
            }
        }

        _history = new float[_tapsPerPhase * 4];
    }

    public double InputRate { get; }

    public double OutputRate { get; }

    /// <summary>Delay through the filter, in output samples.</summary>
    public double GroupDelayOutputSamples => ((_tapsPerPhase * _up) - 1) / 2.0 / _down;

    /// <summary>Resamples interleaved I/Q.</summary>
    public float[] Process(ReadOnlySpan<float> input)
    {
        if (input.Length % 2 != 0)
        {
            throw new ArgumentException("I/Q input must hold whole pairs.", nameof(input));
        }

        var inputPairs = input.Length / 2;
        var lastInput = _inputCount + inputPairs;           // exclusive
        // Output n uses upsampled index n*down, i.e. input index floor(n*down/up).
        var outCount = (int)Math.Max(0, ((lastInput * _up) - (_nextOutput * _down) + _down - 1) / _down);
        var output = new float[outCount * 2];
        var written = 0;

        var inPos = 0;
        while (written < outCount)
        {
            var upIndex = _nextOutput * _down;
            var needInput = upIndex / _up;                  // newest input this output uses
            while (_inputCount <= needInput)
            {
                Push(input[2 * inPos], input[(2 * inPos) + 1]);
                inPos++;
            }

            var phase = _phases[(int)(upIndex % _up)];
            // History holds inputs up to _inputCount-1; the newest one used is needInput.
            var back = (int)(_inputCount - 1 - needInput);
            double re = 0, im = 0;
            var start = _historyIndex + _tapsPerPhase - 1 - back; // position of x[needInput] in the doubled buffer
            for (var j = 0; j < _tapsPerPhase; j++)
            {
                var pos = 2 * (start - j);
                re += phase[j] * _history[pos];
                im += phase[j] * _history[pos + 1];
            }

            output[2 * written] = (float)re;
            output[(2 * written) + 1] = (float)im;
            written++;
            _nextOutput++;
        }

        while (inPos < inputPairs)
        {
            Push(input[2 * inPos], input[(2 * inPos) + 1]);
            inPos++;
        }

        return output;
    }

    private void Push(float re, float im)
    {
        // Doubled ring: each sample is written twice so a window of _tapsPerPhase is always contiguous.
        _history[2 * _historyIndex] = re;
        _history[(2 * _historyIndex) + 1] = im;
        _history[2 * (_historyIndex + _tapsPerPhase)] = re;
        _history[(2 * (_historyIndex + _tapsPerPhase)) + 1] = im;
        _historyIndex = (_historyIndex + 1) % _tapsPerPhase;
        _inputCount++;
    }
}
