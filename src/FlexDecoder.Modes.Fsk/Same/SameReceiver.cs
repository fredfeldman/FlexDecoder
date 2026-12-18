using System.Numerics;
using System.Text;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk.Same;

/// <summary>
/// What was heard: an alert header (voted over its bursts) or an end of message. <paramref name="Bursts"/>
/// is how many copies were heard; <paramref name="Corrected"/> how many characters the vote changed in
/// the copy that was chosen.
/// </summary>
public sealed record SameEvent(SameHeader? Header, bool EndOfMessage, int Bursts, int Corrected, long StartSample, long EndSample, double? SnrDb);

/// <summary>
/// SAME from narrowband FM I/Q: channel filter, FM discriminator, DC removal, audio low-pass, the
/// mark and space tone energies over one bit (<see cref="FskDemodulator"/>), then a Gardner bit
/// clock. A burst starts at "ZCZC" or "NNNN" (up to two bit errors) and is read a character at a
/// time to the header's end. The three copies of a header are voted character by character.
/// </summary>
public sealed class SameReceiver
{
    /// <summary>The carrier counts as present at this many times the noise floor.</summary>
    private const double OnRatio = 3;

    /// <summary>"ZCZC" and "NNNN" as the 32 bits arrive, first character in the low byte.</summary>
    private const uint ZczcBits = 0x435A435A;
    private const uint NnnnBits = 0x4E4E4E4E;

    /// <summary>Timing step per bit at full timing error, in bits.</summary>
    private const double TimingGain = 0.02;

    private readonly double _rate;
    private readonly float[] _iqTaps;
    private readonly float[] _iqHistory;
    private int _iqPos;
    private readonly float[] _taps;
    private readonly float[] _history;
    private int _pos;
    private readonly double _dcAlpha;
    private readonly double _powerAlpha;

    /// <summary>
    /// NOAA Weather Radio keeps its carrier up between messages, so the noise cannot be read
    /// between bursts: it is read in two empty bands beside the channel, ±(9.5–11.5) kHz, when the
    /// stream is wide enough.
    /// </summary>
    private const double SidebandHz = 10_500;
    private const double SidebandHalfWidthHz = 1_000;
    private const double ChannelNoiseBandwidthHz = 14_000;
    private readonly float[]? _sideTaps;
    private readonly float[] _sideHistory = [];
    private int _sidePos;
    private Complex _sideOsc = Complex.One;
    private readonly Complex _sideStep;
    private double _sidePower = -1, _channelPower;
    private readonly double _slowAlpha;
    private double _dc, _power, _noiseFloor = -1, _burstPower;
    private int _settle;
    private long _burstSamples;
    private bool _on;
    private float _prevI = 1, _prevQ;
    private readonly FskDemodulator _demodulator;
    private float[] _audio = [];
    private readonly List<float> _soft = [];
    private readonly double _samplesPerBit;
    private double _next, _mid, _prevD;
    private bool _midTaken;
    private long _sample;

    private uint _register;
    private bool _reading;
    private bool _endOfMessage;
    private readonly StringBuilder _text = new();
    private int _byte, _byteBits, _bad;
    private long _burstStart;

    private readonly List<(string Text, bool Eom, long Start, long End)> _group = [];
    private readonly long _groupGap;
    private List<SameEvent>? _output;

    public SameReceiver(double sampleRate)
    {
        if (sampleRate < 8000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "SAME needs at least 8 kHz.");
        }

        _rate = sampleRate;

        // ±7 kHz before the discriminator: NWR deviates up to ±5 kHz.
        _iqTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate), Math.Min(7000, (0.5 * sampleRate) - 1500) / sampleRate);
        _iqHistory = new float[_iqTaps.Length * 2];
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(800 / sampleRate), 2800 / sampleRate);
        _history = new float[_taps.Length];
        _dcAlpha = 1 - Math.Exp(-1 / (0.02 * sampleRate));
        _powerAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _slowAlpha = 1 - Math.Exp(-1 / (0.2 * sampleRate));
        if (sampleRate / 2 >= SidebandHz + SidebandHalfWidthHz + 200)
        {
            _sideTaps = FirDesign.LowPass(FirDesign.TapsForTransition(600 / sampleRate), SidebandHalfWidthHz / sampleRate);
            _sideHistory = new float[_sideTaps.Length * 4];
            _sideStep = Complex.FromPolarCoordinates(1, 2 * Math.PI * SidebandHz / sampleRate);
        }
        _demodulator = new FskDemodulator(sampleRate, SameSignal.Baud, SameSignal.ShiftHz, SameSignal.CentreHz);
        _samplesPerBit = sampleRate / SameSignal.Baud;
        _next = _samplesPerBit;

        // Copies come a second apart, each up to about 4.5 s long.
        _groupGap = (long)(2.5 * sampleRate);
    }

    public long Samples => _sample;

    /// <summary>A carrier is up.</summary>
    public bool Busy => _on;

    /// <summary>A burst is being read, or copies are waiting for the rest.</summary>
    public bool InMessage => _reading || _group.Count > 0;

    /// <summary>Bursts found (each copy counts).</summary>
    public long Bursts { get; private set; }

    private double? _burstSnrDb;

    /// <summary>Carrier over noise in the channel, dB: measured beside the channel when the stream is wide enough, else over the last transmission.</summary>
    public double? SnrDb
    {
        get => _sideTaps is not null ? ContinuousSnrDb() : _burstSnrDb;
        private set => _burstSnrDb = value;
    }

    public void Process(ReadOnlySpan<float> iq, List<SameEvent> events)
    {
        _output = events;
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
            if (_sideTaps is not null)
            {
                Sidebands(iq[2 * k], iq[(2 * k) + 1], (i * i) + (q * q));
            }

            var re = (i * _prevI) + (q * _prevQ);
            var im = (q * _prevI) - (i * _prevQ);
            _prevI = i;
            _prevQ = q;
            var hz = re == 0 && im == 0 ? 0 : Math.Atan2(im, re) * _rate / (2 * Math.PI);
            _dc += (hz - _dc) * _dcAlpha;

            _history[_pos] = (float)(hz - _dc);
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
            Clock(_soft[k]);
            _sample++;
        }

        if (_group.Count > 0 && !_reading && _sample - _group[^1].End > _groupGap)
        {
            Release();
        }

        _output = null;
    }

    /// <summary>Input ended: copies waiting are voted and released; a burst being read is dropped.</summary>
    public void Flush(List<SameEvent> events)
    {
        _output = events;
        _reading = false;
        if (_group.Count > 0)
        {
            Release();
        }

        _output = null;
    }

    /// <summary>Gardner timing on the soft tone decision (+1 mark, −1 space).</summary>
    private void Clock(double d)
    {
        if (!_midTaken && _sample + 0.5 >= _next - (_samplesPerBit / 2))
        {
            _mid = d;
            _midTaken = true;
        }

        if (_sample + 0.5 < _next)
        {
            return;
        }

        var error = Math.Clamp(_mid * (_prevD - d), -1, 1);
        _prevD = d;
        _midTaken = false;
        _next += _samplesPerBit + (TimingGain * _samplesPerBit * error);
        Bit(d >= 0);
    }

    private void Bit(bool mark)
    {
        _register = (_register >> 1) | (mark ? 0x80000000u : 0);
        if (!_reading)
        {
            if (BitOperations.PopCount(_register ^ ZczcBits) <= 2)
            {
                Start("ZCZC", eom: false);
            }
            else if (BitOperations.PopCount(_register ^ NnnnBits) <= 2)
            {
                Start("NNNN", eom: true);
            }

            return;
        }

        _byte |= (mark ? 1 : 0) << _byteBits;
        if (++_byteBits < 8)
        {
            return;
        }

        var c = (char)(_byte & 0x7F);
        _byte = 0;
        _byteBits = 0;
        if (c is < ' ' or > '~')
        {
            // The preamble of the next copy or the silence after: a burst ends here or is lost.
            if (++_bad > 2 || _endOfMessage)
            {
                End();
            }

            return;
        }

        _text.Append(c);
        if (Complete(_text) || _text.Length >= SameSignal.MaxHeaderLength)
        {
            End();
        }
    }

    private void Start(string first, bool eom)
    {
        _reading = true;
        _endOfMessage = eom;
        _text.Clear().Append(first);
        _byte = 0;
        _byteBits = 0;
        _bad = 0;
        _burstStart = _sample - (long)(32 * _samplesPerBit);
        if (eom)
        {
            End();
        }
    }

    /// <summary>A header ends at the third '-' after the '+'.</summary>
    private static bool Complete(StringBuilder text)
    {
        var plus = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '+')
            {
                plus = i;
            }
        }

        if (plus < 0)
        {
            return false;
        }

        var dashes = 0;
        for (var i = plus + 1; i < text.Length; i++)
        {
            if (text[i] == '-')
            {
                dashes++;
            }
        }

        return dashes >= 3;
    }

    private void End()
    {
        _reading = false;
        _register = 0;
        var text = _text.ToString();
        Bursts++;
        if (_group.Count > 0 && (_group[0].Eom != _endOfMessage || _burstStart - _group[^1].End > _groupGap || _group.Count >= 3))
        {
            Release();
        }

        _group.Add((text, _endOfMessage, _burstStart, _sample));
        if (_group.Count >= 3)
        {
            Release();
        }
    }

    /// <summary>Votes the copies held and reports the result.</summary>
    private void Release()
    {
        var group = _group.ToList();
        _group.Clear();
        var snr = _sideTaps is not null ? ContinuousSnrDb() : _on ? BurstSnrDb : _burstSnrDb;
        if (group[0].Eom)
        {
            _output?.Add(new SameEvent(null, true, group.Count, 0, group[0].Start, group[^1].End, snr));
            return;
        }

        var texts = group.Select(g => g.Text).ToList();
        var voted = Vote(texts, out var corrected);
        var header = SameHeader.Parse(voted);

        // A copy that parses on its own is better than a vote that does not.
        if (header is null)
        {
            foreach (var t in texts)
            {
                if (SameHeader.Parse(t) is { } h)
                {
                    header = h;
                    corrected = 0;
                    break;
                }
            }
        }

        if (header is not null)
        {
            _output?.Add(new SameEvent(header, false, group.Count, corrected, group[0].Start, group[^1].End, snr));
        }
    }

    /// <summary>Character-by-character majority over the copies of the most common length.</summary>
    internal static string Vote(IReadOnlyList<string> texts, out int corrected)
    {
        corrected = 0;
        var length = texts.GroupBy(t => t.Length).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First().Key;
        var same = texts.Where(t => t.Length == length).ToList();
        if (same.Count < 2)
        {
            return same[0];
        }

        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            var best = same.GroupBy(t => t[i]).OrderByDescending(g => g.Count()).First();
            if (best.Count() < same.Count)
            {
                corrected++;
            }

            sb.Append(best.Key);
        }

        return sb.ToString();
    }

    /// <summary>The input mixed up and down by 10.5 kHz and low-passed to ±1 kHz: two noise-only bands.</summary>
    private void Sidebands(float re, float im, double channelPower)
    {
        var x = new Complex(re, im);
        var up = x * _sideOsc;
        var down = x * Complex.Conjugate(_sideOsc);
        _sideOsc *= _sideStep;
        if ((_sidePos & 1023) == 0)
        {
            _sideOsc /= _sideOsc.Magnitude;
        }

        var n = _sideTaps!.Length;
        var at = _sidePos % n;
        _sideHistory[at] = (float)up.Real;
        _sideHistory[at + n] = (float)up.Imaginary;
        _sideHistory[at + (2 * n)] = (float)down.Real;
        _sideHistory[at + (3 * n)] = (float)down.Imaginary;
        _sidePos++;
        double ur = 0, ui = 0, dr = 0, di = 0;
        var p = at;
        for (var t = 0; t < n; t++)
        {
            var w = _sideTaps[t];
            ur += w * _sideHistory[p];
            ui += w * _sideHistory[p + n];
            dr += w * _sideHistory[p + (2 * n)];
            di += w * _sideHistory[p + (3 * n)];
            p = p == 0 ? n - 1 : p - 1;
        }

        var side = ((ur * ur) + (ui * ui) + (dr * dr) + (di * di)) / 2;
        if (_sidePower < 0)
        {
            _sidePower = side;
            _channelPower = channelPower;
        }

        _sidePower += (side - _sidePower) * _slowAlpha;
        _channelPower += (channelPower - _channelPower) * _slowAlpha;
    }

    /// <summary>Carrier over noise in the channel, from the channel power and the noise density beside it, dB.</summary>
    private double? ContinuousSnrDb()
    {
        if (_sidePower <= 0)
        {
            return null;
        }

        var noise = _sidePower / (2 * SidebandHalfWidthHz) * ChannelNoiseBandwidthHz;
        return 10 * Math.Log10(Math.Max(1e-3, (_channelPower - noise) / noise));
    }

    private double BurstSnrDb => 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor));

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
            if (_on && _burstSamples > _rate * 0.02)
            {
                SnrDb = BurstSnrDb;
            }

            _on = false;
            _noiseFloor = Math.Max(1e-12, _noiseFloor * (_power > _noiseFloor ? 1.0005 : 0.9995));
        }
    }
}
