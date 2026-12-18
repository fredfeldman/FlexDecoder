namespace FlexDecoder.Modes.Ale;

/// <summary>
/// Decodes ALE words from complex baseband centred on the ALE tone band (dial +
/// <see cref="AleSignal.BandCentreHz"/>). There is no sync word, so the decoder tracks
/// several symbol-timing phases at once and attempts a word decode at every tone of each;
/// candidates found at nearby times are reduced to the best one.
/// </summary>
public sealed class AleDecoder
{
    private readonly AleToneDemodulator _demod;
    private readonly AleWordCodec _codec;
    private readonly int _phases;
    private readonly int _step;
    private readonly int[][] _tones;      // per phase: ring of the last 49 tones
    private readonly int[] _toneCount;
    private readonly int[] _toneNext;
    private readonly byte[] _bits = new byte[AleSignal.BitsPerWord];
    private readonly List<AleWord> _pending = [];
    private readonly int _wordSamples;
    private long _sample;

    /// <param name="sampleRate">Channel rate; must give a whole number of samples per 8 ms (e.g. 8000 or 12000 Hz).</param>
    /// <param name="phases">Timing phases tracked per symbol; 8 keeps timing within 0.5 ms.</param>
    public AleDecoder(double sampleRate, AleWordCodec? codec = null, int phases = 8)
    {
        _demod = new AleToneDemodulator(sampleRate);
        _codec = codec ?? new AleWordCodec();
        if (phases < 1 || _demod.SymbolSamples % phases != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(phases), $"Phases must divide the {_demod.SymbolSamples} samples per symbol.");
        }

        _phases = phases;
        _step = _demod.SymbolSamples / phases;
        _tones = new int[phases][];
        for (var p = 0; p < phases; p++)
        {
            _tones[p] = new int[AleSignal.TonesPerWord];
        }

        _toneCount = new int[phases];
        _toneNext = new int[phases];
        _wordSamples = AleSignal.TonesPerWord * _demod.SymbolSamples;
    }

    public double SampleRate => _demod.SampleRate;

    /// <summary>Samples processed so far.</summary>
    public long SamplesProcessed => _sample;

    /// <summary>Processes interleaved I/Q and returns the words that are now final.</summary>
    public IReadOnlyList<AleWord> Process(ReadOnlySpan<float> iq)
    {
        if (iq.Length % 2 != 0)
        {
            throw new ArgumentException("I/Q input must hold whole pairs.", nameof(iq));
        }

        for (var i = 0; i < iq.Length; i += 2)
        {
            _demod.Push(iq[i], iq[i + 1]);
            _sample++;
            if (_sample % _step == 0 && _sample >= _demod.SymbolSamples)
            {
                OnSymbol((int)((_sample / _step) % _phases));
            }
        }

        return TakeFinal(_sample - _wordSamples - (_wordSamples / 2));
    }

    /// <summary>Returns every word still waiting for a possibly better candidate (end of input).</summary>
    public IReadOnlyList<AleWord> Flush() => TakeFinal(long.MaxValue);

    private void OnSymbol(int phase)
    {
        var ring = _tones[phase];
        ring[_toneNext[phase]] = _demod.Decide();
        _toneNext[phase] = (_toneNext[phase] + 1) % ring.Length;
        if (_toneCount[phase] < ring.Length)
        {
            _toneCount[phase]++;
            if (_toneCount[phase] < ring.Length)
            {
                return;
            }
        }

        // The ring now holds the last 49 tones, oldest at _toneNext.
        for (var t = 0; t < ring.Length; t++)
        {
            AleWordCodec.ToneToBits(ring[(_toneNext[phase] + t) % ring.Length], _bits.AsSpan(3 * t, 3));
        }

        if (_codec.TryDecode(_bits) is { } decoded)
        {
            AddCandidate(new AleWord(decoded.Word, _sample - _wordSamples, decoded.Unanimous, decoded.Corrected));
        }
    }

    private void AddCandidate(AleWord candidate)
    {
        // Words are 392 ms apart; anything within half of that is the same word at another phase.
        var half = _wordSamples / 2;
        for (var i = 0; i < _pending.Count; i++)
        {
            if (Math.Abs(_pending[i].StartSample - candidate.StartSample) < half)
            {
                if (Score(candidate) > Score(_pending[i]))
                {
                    _pending[i] = candidate;
                }

                return;
            }
        }

        _pending.Add(candidate);
    }

    private static int Score(AleWord w) => w.Unanimous - (2 * w.Corrected);

    private List<AleWord> TakeFinal(long before)
    {
        var final = _pending.Where(w => w.StartSample < before).OrderBy(w => w.StartSample).ToList();
        if (final.Count > 0)
        {
            _pending.RemoveAll(w => w.StartSample < before);
        }

        return final;
    }
}
