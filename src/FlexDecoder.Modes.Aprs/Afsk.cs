using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Aprs;

/// <summary>
/// The VHF packet modem: Bell 202 AFSK, 1200 bit/s, mark 1200 Hz and space 2200 Hz (Wikipedia,
/// "Bell 202"; "Automatic Packet Reporting System": APRS in its usual form is AX.25 over
/// 1200 bit/s Bell 202 AFSK), sent over narrowband FM.
/// </summary>
public static class Bell202
{
    public const double Baud = 1200;
    public const double MarkHz = 1200;
    public const double SpaceHz = 2200;
}

/// <summary>
/// Makes what an APRS transmitter sends, for tests and the simulator: AX.25 frame → FCS →
/// HDLC bits → NRZI → Bell 202 tones (phase-continuous) → FM, as complex baseband centred on
/// the carrier.
/// </summary>
public static class AfskEncoder
{
    /// <summary>Peak deviation of the FM transmitter for full-scale audio, Hz.</summary>
    public const double DefaultDeviationHz = 3000;

    /// <summary>Audio for one frame, amplitude 1.</summary>
    /// <param name="preambleFlags">Flags before the frame (TXDELAY); APRS's default 300 ms is 45 flags.</param>
    /// <param name="spaceGainDb">Space tone level relative to mark: positive for pre-emphasis, negative for de-emphasis.</param>
    public static float[] Audio(Ax25Frame frame, double sampleRate, int preambleFlags = 32, double spaceGainDb = 0, double phase = 0)
    {
        var bits = HdlcEncoder.Encode(Ax25Fcs.Append(frame.ToOctets()), preambleFlags);
        var line = HdlcEncoder.Nrzi(bits);
        var samplesPerBit = sampleRate / Bell202.Baud;
        var n = (int)Math.Ceiling(line.Length * samplesPerBit);
        var audio = new float[n];
        var spaceGain = Math.Pow(10, spaceGainDb / 20);
        var markLevel = spaceGain > 1 ? 1 / spaceGain : 1;
        var spaceLevel = spaceGain > 1 ? 1 : spaceGain;
        for (var i = 0; i < n; i++)
        {
            var mark = line[Math.Min(line.Length - 1, (int)(i / samplesPerBit))];
            phase += 2 * Math.PI * (mark ? Bell202.MarkHz : Bell202.SpaceHz) / sampleRate;
            audio[i] = (float)(Math.Sin(phase) * (mark ? markLevel : spaceLevel));
        }

        return audio;
    }

    /// <summary>Audio frequency-modulated onto a carrier at 0 Hz: interleaved I/Q, unit amplitude.</summary>
    public static float[] Fm(ReadOnlySpan<float> audio, double sampleRate, double deviationHz = DefaultDeviationHz, double carrierPhase = 0)
    {
        var iq = new float[audio.Length * 2];
        var phase = carrierPhase;
        for (var i = 0; i < audio.Length; i++)
        {
            phase += 2 * Math.PI * deviationHz * audio[i] / sampleRate;
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }

    /// <summary>One frame as FM I/Q.</summary>
    public static float[] Encode(Ax25Frame frame, double sampleRate, int preambleFlags = 32, double deviationHz = DefaultDeviationHz, double spaceGainDb = 0) =>
        Fm(Audio(frame, sampleRate, preambleFlags, spaceGainDb), sampleRate, deviationHz);
}

/// <summary>
/// Receives Bell 202 AFSK packets from narrowband FM I/Q: FM discriminator, DC removal (a
/// carrier offset becomes DC) and audio low-pass, mark and space energy over one bit, then
/// several slicers side by side, each weighting the space tone differently so frames survive
/// the tilt that pre-emphasis and de-emphasis put between the two tones. Each slicer has its
/// own bit clock, NRZI decoder and HDLC deframer; a frame decoded by more than one is reported once.
/// </summary>
public sealed class AfskReceiver
{
    /// <summary>Space-tone weights of the slicers: 0 and ±4.4 dB, ±8.9 dB.</summary>
    private static readonly double[] SpaceWeights = [1, 0.6, 1.66, 0.36, 2.78];

    private readonly double _rate;
    private readonly int _window;
    private readonly float[] _audioTaps;
    private readonly float[] _audioHistory;
    private int _audioPos;
    private readonly (double Re, double Im)[] _markRing;
    private readonly (double Re, double Im)[] _spaceRing;
    private int _ringPos;
    private double _markRe, _markIm, _spaceRe, _spaceIm;
    private readonly double _markStep, _spaceStep;
    private double _markPhase, _spacePhase;
    private readonly double _dcAlpha;
    private double _dc;
    private float _prevI = 1, _prevQ;
    private readonly Slicer[] _slicers;
    private long _sample;
    private readonly List<(long End, ulong Hash)> _recent = [];

    public AfskReceiver(double sampleRate)
    {
        if (sampleRate < 4 * Bell202.SpaceHz)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "AFSK needs at least 8.8 kHz.");
        }

        _rate = sampleRate;
        _window = Math.Max(4, (int)Math.Round(sampleRate / Bell202.Baud));
        _markRing = new (double, double)[_window];
        _spaceRing = new (double, double)[_window];
        _markStep = 2 * Math.PI * Bell202.MarkHz / sampleRate;
        _spaceStep = 2 * Math.PI * Bell202.SpaceHz / sampleRate;

        // Audio passband up to 2.8 kHz, stopband from 4.2 kHz: FM discriminator noise rises with frequency.
        var cutoff = Math.Min(3500, (sampleRate / 2) - 500);
        _audioTaps = FirDesign.LowPass(FirDesign.TapsForTransition(1400 / sampleRate), cutoff / sampleRate);
        _audioHistory = new float[_audioTaps.Length];

        // DC removal with a time constant of about 20 ms (far below the 1200 Hz mark tone).
        _dcAlpha = 1 - Math.Exp(-1 / (0.02 * sampleRate));
        _slicers = [.. SpaceWeights.Select(w => new Slicer(w, Bell202.Baud / sampleRate))];
    }

    public double SampleRate => _rate;

    /// <summary>Samples processed since the start.</summary>
    public long Samples => _sample;

    /// <summary>Some slicer is inside a frame or its preamble.</summary>
    public bool Busy => _slicers.Any(s => s.Hdlc.InFrame || s.Hdlc.FlagRun >= 3);

    /// <summary>Frames that had a preamble but failed the FCS, on the unweighted slicer.</summary>
    public long BadFrames => _slicers[0].Hdlc.BadFrames;

    /// <summary>
    /// Packets heard (a preamble and a closing flag on the unweighted slicer) that no slicer
    /// decoded: what the user sees on the waterfall but gets nothing from, as with a weak signal.
    /// </summary>
    public long FailedFrames => Interlocked.Read(ref _failed);

    private readonly List<long> _pendingBad = [];
    private long _failed;

    /// <summary>Processes interleaved I/Q; frames that checked are added to <paramref name="frames"/>.</summary>
    public void Process(ReadOnlySpan<float> iq, List<HdlcFrame> frames)
    {
        var n = iq.Length / 2;
        var taps = _audioTaps;
        var length = taps.Length;
        for (var k = 0; k < n; k++)
        {
            var i = iq[2 * k];
            var q = iq[(2 * k) + 1];

            // FM discriminator: the phase step from the previous sample, in Hz.
            var re = (i * _prevI) + (q * _prevQ);
            var im = (q * _prevI) - (i * _prevQ);
            _prevI = i;
            _prevQ = q;
            var hz = (float)(Math.Atan2(im, re) * _rate / (2 * Math.PI));
            if (re == 0 && im == 0)
            {
                hz = 0;
            }

            _dc += (hz - _dc) * _dcAlpha;
            var x = hz - (float)_dc;

            // Audio low-pass (direct-form FIR over a circular history).
            _audioHistory[_audioPos] = x;
            double y = 0;
            var p = _audioPos;
            for (var t = 0; t < length; t++)
            {
                y += taps[t] * _audioHistory[p];
                p = p == 0 ? length - 1 : p - 1;
            }

            _audioPos = _audioPos + 1 == length ? 0 : _audioPos + 1;

            // Mark and space energy over the last bit: sliding complex correlations.
            _markPhase += _markStep;
            _spacePhase += _spaceStep;
            if (_markPhase > Math.PI)
            {
                _markPhase -= 2 * Math.PI;
            }

            if (_spacePhase > Math.PI)
            {
                _spacePhase -= 2 * Math.PI;
            }

            var mRe = y * Math.Cos(_markPhase);
            var mIm = y * Math.Sin(_markPhase);
            var sRe = y * Math.Cos(_spacePhase);
            var sIm = y * Math.Sin(_spacePhase);
            var oldM = _markRing[_ringPos];
            var oldS = _spaceRing[_ringPos];
            _markRing[_ringPos] = (mRe, mIm);
            _spaceRing[_ringPos] = (sRe, sIm);
            _ringPos = _ringPos + 1 == _window ? 0 : _ringPos + 1;
            _markRe += mRe - oldM.Re;
            _markIm += mIm - oldM.Im;
            _spaceRe += sRe - oldS.Re;
            _spaceIm += sIm - oldS.Im;
            if ((_sample & 0xFFFFF) == 0)
            {
                Resum();
            }

            var mark = Math.Sqrt((_markRe * _markRe) + (_markIm * _markIm));
            var space = Math.Sqrt((_spaceRe * _spaceRe) + (_spaceIm * _spaceIm));
            var bad = _slicers[0].Hdlc.BadFrames;
            foreach (var slicer in _slicers)
            {
                if (slicer.Add(mark, space, _sample) is { } frame)
                {
                    Report(frame, frames);
                }
            }

            // Another slicer may already have decoded this packet a few bits earlier.
            if (_slicers[0].Hdlc.BadFrames != bad && !_recent.Any(r => Math.Abs(r.End - _sample) <= 4 * _window))
            {
                _pendingBad.Add(_sample);
            }

            _sample++;
        }

        _recent.RemoveAll(r => r.End < _sample - (long)_rate);

        // A packet the plain slicer got wrong failed unless another slicer decoded it: give
        // the others a few bits to finish, as Report's duplicate check does.
        var settled = _sample - (4 * _window);
        Interlocked.Add(ref _failed, _pendingBad.RemoveAll(end => end < settled));
    }

    /// <summary>Starts afresh (the samples broke off).</summary>
    public void Reset()
    {
        foreach (var slicer in _slicers)
        {
            slicer.Hdlc.Reset();
        }
    }

    private void Report(HdlcFrame frame, List<HdlcFrame> frames)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in frame.Octets)
        {
            hash = (hash ^ b) * 1099511628211UL;
        }

        // The same frame from another slicer ends within a few bits of the first copy.
        var near = (long)(4 * _window);
        _pendingBad.RemoveAll(end => Math.Abs(end - frame.EndSample) <= near);
        if (_recent.Any(r => r.Hash == hash && Math.Abs(r.End - frame.EndSample) <= near))
        {
            return;
        }

        _recent.Add((frame.EndSample, hash));

        // A bit is decided once the audio filter has passed its end: take that delay off.
        var delay = (_audioTaps.Length - 1) / 2;
        frames.Add(frame with { StartSample = frame.StartSample - delay, EndSample = frame.EndSample - delay });
    }

    private void Resum()
    {
        (_markRe, _markIm, _spaceRe, _spaceIm) = (0, 0, 0, 0);
        for (var t = 0; t < _window; t++)
        {
            _markRe += _markRing[t].Re;
            _markIm += _markRing[t].Im;
            _spaceRe += _spaceRing[t].Re;
            _spaceIm += _spaceRing[t].Im;
        }
    }

    /// <summary>One slicer: decision, bit clock, NRZI, HDLC.</summary>
    private sealed class Slicer(double spaceWeight, double bitsPerSample)
    {
        private double _phase;
        private bool _lastSign;
        private bool _lastLevel;

        public HdlcDecoder Hdlc { get; } = new();

        public HdlcFrame? Add(double mark, double space, long sample)
        {
            var level = mark > space * spaceWeight;

            // A tone change marks a bit boundary half a bit before the correlation is best
            // centred on a bit: pull the clock so that boundaries fall at phase 0.5.
            if (level != _lastSign)
            {
                _lastSign = level;
                var gain = Hdlc.InFrame ? 0.25 : 0.5;
                _phase -= (_phase - 0.5) * gain;
            }

            _phase += bitsPerSample;
            if (_phase < 1)
            {
                return null;
            }

            _phase -= 1;
            var bit = level == _lastLevel; // NRZI: no change is a 1
            _lastLevel = level;
            return Hdlc.Add(bit, sample);
        }
    }
}
