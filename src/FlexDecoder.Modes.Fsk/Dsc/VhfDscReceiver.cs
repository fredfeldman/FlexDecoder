using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk.Dsc;

/// <summary>
/// VHF DSC on channel 70 (ITU-R M.493): 1200 Bd, the B state (1) at 2100 Hz and the Y state (0)
/// at 1300 Hz, an audio subcarrier on an FM transmitter with 6 dB/octave pre-emphasis. Symbols,
/// phasing, DX/RX time diversity and the ECC are the same as at MF/HF.
/// </summary>
public static class VhfDsc
{
    public const double Baud = 1200;
    public const double BHz = 2100;
    public const double YHz = 1300;
    public const double CentreHz = (BHz + YHz) / 2;
    public const double ShiftHz = BHz - YHz;

    /// <summary>Channel 70.</summary>
    public const double Channel70Hz = 156_525_000;

    /// <summary>Dot pattern before phasing at VHF, bits.</summary>
    public const int DotBits = 20;

    /// <summary>The standard 750 µs FM pre-emphasis time constant (6 dB/octave from about 212 Hz).</summary>
    public const double EmphasisSeconds = 750e-6;
}

/// <summary>What a VHF DSC transmitter sends, for tests and sweeps: DSC bits → tones → FM.</summary>
public static class VhfDscEncoder
{
    public const double DefaultDeviationHz = 3000;

    /// <summary>
    /// Phase-continuous tones for <paramref name="bits"/> (true = B, 2100 Hz). With pre-emphasis the
    /// 1300 Hz tone is sent 1300/2100 as loud (−4.2 dB), as a 6 dB/octave network makes it.
    /// </summary>
    public static float[] Audio(IReadOnlyList<bool> bits, double sampleRate, bool preEmphasis = true, double phase = 0)
    {
        var samplesPerBit = sampleRate / VhfDsc.Baud;
        var n = (int)Math.Ceiling(bits.Count * samplesPerBit);
        var audio = new float[n];
        for (var i = 0; i < n; i++)
        {
            var b = bits[Math.Min(bits.Count - 1, (int)(i / samplesPerBit))];
            var hz = b ? VhfDsc.BHz : VhfDsc.YHz;
            phase += 2 * Math.PI * hz / sampleRate;
            audio[i] = (float)(Math.Sin(phase) * (preEmphasis ? hz / VhfDsc.BHz : 1));
        }

        return audio;
    }

    /// <summary>Audio frequency-modulated onto a carrier at <paramref name="carrierHz"/>: interleaved I/Q, unit amplitude.</summary>
    public static float[] Fm(ReadOnlySpan<float> audio, double sampleRate, double deviationHz = DefaultDeviationHz, double carrierHz = 0)
    {
        var iq = new float[audio.Length * 2];
        double phase = 0;
        for (var i = 0; i < audio.Length; i++)
        {
            phase += 2 * Math.PI * ((deviationHz * audio[i]) + carrierHz) / sampleRate;
            if (phase > Math.PI)
            {
                phase -= 2 * Math.PI;
            }
            else if (phase < -Math.PI)
            {
                phase += 2 * Math.PI;
            }

            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }

    /// <summary>A whole call as FM I/Q.</summary>
    /// <param name="message">Format specifier (once) through EOS.</param>
    public static float[] Encode(IReadOnlyList<int> message, double sampleRate, DscBitOrder? order = null, double deviationHz = DefaultDeviationHz,
        double carrierHz = 0, bool preEmphasis = true, int dotBits = VhfDsc.DotBits) =>
        Fm(Audio(DscEncoder.Encode(message, order, dotBits), sampleRate, preEmphasis), sampleRate, deviationHz, carrierHz);
}

/// <summary>
/// VHF DSC from narrowband FM I/Q: channel filter, FM discriminator, DC removal (a carrier offset becomes DC),
/// de-emphasis, audio low-pass, then the 1300/2100 Hz tone energies over one bit. Calls are
/// short bursts, too short for a bit clock to pull in reliably, so instead eight slicers sample
/// the tone decision at eight fixed phases of the bit, each feeding its own
/// <see cref="DscReceiver"/>; the best copy of each call is kept.
/// </summary>
public sealed class VhfDscReceiver
{
    private const int Phases = 8;

    /// <summary>The carrier counts as present at this many times the noise floor.</summary>
    private const double OnRatio = 3;

    private readonly double _rate;
    private readonly float[] _taps;
    private readonly float[] _history;
    private readonly float[] _iqTaps;
    private readonly float[] _iqHistory;
    private int _iqPos;
    private int _pos;
    private readonly double _dcAlpha;
    private readonly double _emphasisAlpha;
    private readonly double _powerAlpha;
    private double _dc, _deemphasised, _power, _noiseFloor = -1, _burstPower;
    private int _settle;
    private long _burstSamples;
    private bool _on;
    private float _prevI = 1, _prevQ;
    private readonly FskDemodulator _demodulator;
    private float[] _audio = [];
    private readonly List<float> _soft = [];
    private readonly Slicer[] _slicers;
    private readonly List<FskSymbol> _symbols = [];
    private readonly List<DscFrame> _found = [];
    private readonly List<(DscFrame Frame, long Due)> _pending = [];
    private readonly long _holdSamples;
    private readonly long _sameCallSamples;
    private long _sample;

    public VhfDscReceiver(double sampleRate)
    {
        if (sampleRate < 9600)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "VHF DSC needs at least 9.6 kHz.");
        }

        _rate = sampleRate;

        // Audio passband to 2.6 kHz (the 2100 Hz tone and its first sidebands), stopband from
        // 3.8 kHz: FM noise rises with frequency.
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(1200 / sampleRate), 3200 / sampleRate);
        _history = new float[_taps.Length];

        // Channel filter before the discriminator, ±6 kHz: Carson's bandwidth of a call with
        // ±3 kHz deviation and a 2100 Hz tone is about ±5 kHz, and less noise in means a lower FM threshold.
        _iqTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate), 6000 / sampleRate);
        _iqHistory = new float[_iqTaps.Length * 2];

        // DC removal over about 3 ms: quick enough to settle inside the 20-bit dot pattern, and
        // still 30 dB below the 1300 Hz tone.
        _dcAlpha = 1 - Math.Exp(-1 / (0.003 * sampleRate));
        _emphasisAlpha = 1 - Math.Exp(-1 / (VhfDsc.EmphasisSeconds * sampleRate));
        _powerAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _demodulator = new FskDemodulator(sampleRate, VhfDsc.Baud, VhfDsc.ShiftHz, VhfDsc.CentreHz);
        var samplesPerBit = sampleRate / VhfDsc.Baud;
        _slicers = [.. Enumerable.Range(0, Phases).Select(k => new Slicer(samplesPerBit, k * samplesPerBit / Phases))];
        _holdSamples = (long)(0.25 * sampleRate);
        _sameCallSamples = (long)(0.1 * sampleRate);
    }

    public double SampleRate => _rate;

    public long Samples => _sample;

    /// <summary>A carrier is up.</summary>
    public bool Busy => _on;

    /// <summary>Some slicer is reading a call.</summary>
    public bool InMessage => _slicers.Any(s => s.Dsc.InMessage);

    /// <summary>Distinct calls framed (phasing, format specifier and EOS found), whether or not they checked.</summary>
    public long Calls { get; private set; }

    /// <summary>Carrier over noise in the channel during the last burst, dB; null before the first.</summary>
    public double? SnrDb { get; private set; }

    /// <summary>Processes interleaved I/Q; calls are added to <paramref name="frames"/> a quarter second after they end.</summary>
    public void Process(ReadOnlySpan<float> iq, List<DscFrame> frames)
    {
        var n = iq.Length / 2;
        if (_audio.Length < 2 * n)
        {
            _audio = new float[2 * n];
        }

        for (var k = 0; k < n; k++)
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
            Level((i * i) + (q * q));

            var re = (i * _prevI) + (q * _prevQ);
            var im = (q * _prevI) - (i * _prevQ);
            _prevI = i;
            _prevQ = q;
            var hz = re == 0 && im == 0 ? 0 : Math.Atan2(im, re) * _rate / (2 * Math.PI);

            _dc += (hz - _dc) * _dcAlpha;
            _deemphasised += (hz - _dc - _deemphasised) * _emphasisAlpha;

            _history[_pos] = (float)_deemphasised;
            double y = 0;
            var p = _pos;
            for (var t = 0; t < _taps.Length; t++)
            {
                y += _taps[t] * _history[p];
                p = p == 0 ? _taps.Length - 1 : p - 1;
            }

            _pos = _pos + 1 == _taps.Length ? 0 : _pos + 1;
            _audio[2 * k] = (float)y;
            _audio[(2 * k) + 1] = 0;
        }

        _soft.Clear();
        _demodulator.Process(_audio.AsSpan(0, 2 * n), _soft);
        for (var k = 0; k < n; k++)
        {
            foreach (var slicer in _slicers)
            {
                if (slicer.Take(_sample))
                {
                    _symbols.Clear();
                    _symbols.Add(new FskSymbol(_soft[k], _sample));
                    _found.Clear();
                    slicer.Dsc.Add(_symbols, _found);
                    foreach (var f in _found)
                    {
                        Offer(f);
                    }
                }
            }

            _sample++;
        }

        Release(frames, all: false);
    }

    /// <summary>Input ended: calls held back are released, calls in progress dropped.</summary>
    public void Flush(List<DscFrame> frames)
    {
        Release(frames, all: true);
        foreach (var s in _slicers)
        {
            s.Dsc.Reset();
            s.Restart(_sample);
        }
    }

    /// <summary>The same call from several slicers: the one that checked, with fewest errors, wins.</summary>
    private void Offer(DscFrame frame)
    {
        for (var j = 0; j < _pending.Count; j++)
        {
            var other = _pending[j].Frame;
            if (Math.Abs(other.Sample - frame.Sample) <= _sameCallSamples)
            {
                if (Score(frame) > Score(other))
                {
                    _pending[j] = (frame, _pending[j].Due);
                }

                return;
            }
        }

        Calls++;
        _pending.Add((frame, _sample + _holdSamples));
    }

    private static int Score(DscFrame f) => (f.EccOk ? 1_000_000 : 0) - (f.Errors * 100) - f.Corrected;

    private void Release(List<DscFrame> frames, bool all)
    {
        for (var j = 0; j < _pending.Count;)
        {
            if (all || _pending[j].Due <= _sample)
            {
                frames.Add(_pending[j].Frame);
                _pending.RemoveAt(j);
            }
            else
            {
                j++;
            }
        }
    }

    /// <summary>Carrier over noise of the transmission going on now, dB.</summary>
    private double BurstSnrDb => 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor));

    /// <summary>Carrier power against a slowly tracked noise floor, for the SNR shown and <see cref="Busy"/>.</summary>
    private void Level(double power)
    {
        _power += (power - _power) * _powerAlpha;
        if (_noiseFloor < 0)
        {
            if (++_settle > _rate * 0.004)
            {
                _noiseFloor = Math.Max(_power, 1e-12);
            }

            return;
        }

        if (_power > OnRatio * _noiseFloor)
        {
            if (!_on)
            {
                _on = true;
                _burstPower = _power;
                _burstSamples = 0;
            }

            _burstPower += 0.001 * (_power - _burstPower);
            _burstSamples++;
        }
        else
        {
            // A blip of noise over the threshold is not a transmission: it leaves the SNR alone.
            if (_on && _burstSamples > _rate * 0.02)
            {
                SnrDb = BurstSnrDb;
            }

            _on = false;

            _noiseFloor = Math.Max(1e-12, _noiseFloor * (_power > _noiseFloor ? 1.0005 : 0.9995));
        }
    }

    /// <summary>One sampling phase of the bit with its own DSC symbol reader.</summary>
    private sealed class Slicer(double samplesPerBit, double offset)
    {
        private readonly double _offset = offset;
        private readonly double _step = samplesPerBit;
        private double _next = offset;

        public DscReceiver Dsc { get; } = new();

        public bool Take(long sample)
        {
            if (sample + 0.5 < _next)
            {
                return false;
            }

            _next += _step;
            return true;
        }

        public void Restart(long sample) => _next = sample + _offset;
    }
}
