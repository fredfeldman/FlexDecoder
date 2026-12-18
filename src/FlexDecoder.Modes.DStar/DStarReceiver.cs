using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.DStar;

/// <summary>Where a transmission's header came from.</summary>
public enum DStarHeaderSource
{
    /// <summary>Not received: the transmission was joined after its start and no copy came in slow data.</summary>
    None,

    /// <summary>The radio header at the start.</summary>
    Radio,

    /// <summary>The copy repeated in slow data.</summary>
    SlowData,
}

/// <summary>How a transmission ended.</summary>
public enum DStarEnd
{
    /// <summary>The end pattern was received.</summary>
    EndPattern,

    /// <summary>Two data syncs in a row were missing.</summary>
    LostSync,

    /// <summary>The input ended during it.</summary>
    InputEnded,
}

/// <summary>One D-STAR DV transmission.</summary>
/// <param name="Corrected">Coded header bits the Viterbi decoder put right (radio header only).</param>
/// <param name="Frames">Voice frames received (20 ms each).</param>
public sealed record DStarTransmission(DStarHeader? Header, DStarHeaderSource HeaderSource, int Corrected, string? Message, bool MessageComplete,
    IReadOnlyList<string> GpsLines, int Frames, DStarEnd End, bool Inverted, long StartSample, long EndSample, double? SnrDb)
{
    public TimeSpan Duration => TimeSpan.FromMilliseconds(Frames * 20);
}

/// <summary>
/// D-STAR DV from narrowband FM I/Q: channel filter (±5 kHz), FM discriminator, 3 kHz low-pass,
/// a threshold midway between trackers of the high and low frequency levels (a tuning error moves
/// both), and a Gardner bit clock at 4800 bit/s sampling between input samples. The bits go to two
/// framers, one for each frequency sense, since the specification's drawing of which tone is 1 did
/// not survive in the copy read.
/// </summary>
public sealed class DStarReceiver
{
    private const double OnRatio = 3;
    private const double TimingGain = 0.02;
    private const double LevelAlpha = 0.02;

    private readonly double _rate;
    private readonly float[] _iqTaps;
    private readonly float[] _iqHistory;
    private int _iqPos;
    private readonly float[] _taps;
    private readonly float[] _history;
    private int _pos;
    private float _prevI = 1, _prevQ;
    private readonly double _sps;
    private double _next, _midTime;
    private bool _midTaken;
    private double _mid, _prevD, _lastY;
    private double _hi = 0.7 * DStar.DeviationHz, _lo = -0.7 * DStar.DeviationHz;

    /// <summary>The mean of the last bits' values: a tuning error, while hunting (the bit sync alternates).</summary>
    private double _mean;
    private long _sample;
    private readonly Framer[] _framers;
    private List<DStarTransmission>? _output;

    private readonly double _powerAlpha;
    private double _power, _noiseFloor = -1, _burstPower;
    private int _settle;
    private long _burstSamples;
    private bool _on;
    private long _offSamples;

    public DStarReceiver(double sampleRate)
    {
        if (sampleRate < 12_000)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "D-STAR needs at least 12 kHz.");
        }

        _rate = sampleRate;
        _iqTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate) | 1, Math.Min(5000, (0.5 * sampleRate) - 1500) / sampleRate);
        _iqHistory = new float[_iqTaps.Length * 2];
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(1500 / sampleRate) | 1, 3000 / sampleRate);
        _history = new float[_taps.Length];
        _sps = sampleRate / DStar.BitRate;
        _next = _sps;
        _midTime = _next - (_sps / 2);
        _powerAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _framers = [new Framer(this, inverted: false), new Framer(this, inverted: true)];
    }

    public long Samples => _sample;

    /// <summary>A transmission is being received.</summary>
    public bool InTransmission => _framers.Any(f => f.Active);

    /// <summary>Transmissions found (header or data sync).</summary>
    public long Found { get; private set; }

    /// <summary>Carrier over noise in the channel during the last transmission, dB.</summary>
    public double? SnrDb { get; private set; }

    private double? CurrentSnrDb => _on ? 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor)) : SnrDb;

    public void Process(ReadOnlySpan<float> iq, List<DStarTransmission> output)
    {
        _output = output;
        for (var k = 0; k + 1 < iq.Length; k += 2)
        {
            _iqHistory[_iqPos] = iq[k];
            _iqHistory[_iqPos + _iqTaps.Length] = iq[k + 1];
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

            _history[_pos] = (float)hz;
            double y = 0;
            var p = _pos;
            for (var t = 0; t < _taps.Length; t++)
            {
                y += _taps[t] * _history[p];
                p = p == 0 ? _taps.Length - 1 : p - 1;
            }

            _pos = _pos + 1 == _taps.Length ? 0 : _pos + 1;
            Clock(y);
            _lastY = y;
            _sample++;
        }

        _output = null;
    }

    /// <summary>Input ended: a transmission being received is reported as it stands.</summary>
    public void Flush(List<DStarTransmission> output)
    {
        _output = output;
        foreach (var f in _framers)
        {
            f.Finish(DStarEnd.InputEnded);
        }

        _output = null;
    }

    /// <summary>Gardner timing, sampling by linear interpolation between input samples.</summary>
    private void Clock(double y)
    {
        if (!_midTaken && _sample >= _midTime)
        {
            _mid = _lastY + ((y - _lastY) * (_midTime - (_sample - 1)));
            _midTaken = true;
        }

        if (_sample < _next)
        {
            return;
        }

        var value = _lastY + ((y - _lastY) * (_next - (_sample - 1)));
        var centre = (_hi + _lo) / 2;
        var half = Math.Max(150, (_hi - _lo) / 2);
        var d = value - centre;
        var m = _mid - centre;
        var error = Math.Clamp(m * (_prevD - d) / (half * half), -1, 1);
        _prevD = d;
        _next += _sps + (TimingGain * _sps * error);
        _midTime = _next - (_sps / 2);
        _midTaken = false;

        if (d > 0)
        {
            _hi += LevelAlpha * (value - _hi);
        }
        else
        {
            _lo += LevelAlpha * (value - _lo);
        }

        // While nothing is being received, let the levels follow the mean of the last 16 bits, so
        // that a tuning error is taken out during the bit sync.
        _mean += (value - _mean) / 16;
        if (!InTransmission)
        {
            var shift = 0.2 * (_mean - centre);
            _hi += shift;
            _lo += shift;
        }

        var soft = (float)Math.Clamp(d / half, -1.5, 1.5);
        foreach (var f in _framers)
        {
            f.Bit(soft);
        }
    }

    private void Report(DStarTransmission t)
    {
        _output?.Add(t);
    }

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
            _offSamples = 0;
        }
        else
        {
            // The carrier has gone for 0.2 s: a transmission that did not send its end pattern is over.
            if (++_offSamples == (long)(0.2 * _rate) && _burstSamples > _rate * 0.1)
            {
                foreach (var f in _framers)
                {
                    f.Finish(DStarEnd.LostSync);
                }
            }

            if (_on && _burstSamples > _rate * 0.02)
            {
                SnrDb = 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor));
            }

            _on = false;
            _noiseFloor = Math.Max(1e-12, _noiseFloor * (_power > _noiseFloor ? 1.0005 : 0.9995));
        }
    }

    private static ulong Pattern(bool[] bits)
    {
        ulong v = 0;
        foreach (var b in bits)
        {
            v = (v << 1) | (b ? 1UL : 0);
        }

        return v;
    }

    private static readonly ulong StartPattern = Pattern([.. DStar.Bits("1010101010101010"), .. DStar.FrameSync]);
    private const ulong StartMask = (1UL << 31) - 1;
    private static readonly ulong SyncPattern = Pattern(DStar.DataSync);
    private const ulong SyncMask = (1UL << 24) - 1;
    private static readonly ulong EndPattern = Pattern(DStar.EndPattern);
    private const ulong EndMask = (1UL << 48) - 1;

    /// <summary>Frames one frequency sense's bits.</summary>
    private sealed class Framer(DStarReceiver receiver, bool inverted)
    {
        private enum State
        {
            Hunt,
            Header,
            Voice,
        }

        private State _state;
        private ulong _reg;
        private readonly float[] _soft = new float[DStar.HeaderBits];
        private int _count;
        private int _bit;
        private int _k;
        private int _frames, _goodSyncs, _missed, _corrected;
        private DStarHeader? _header;
        private DStarSlowData _slow = new();
        private long _start;

        public bool Active => _state != State.Hunt;

        public void Bit(float soft)
        {
            if (inverted)
            {
                soft = -soft;
            }

            var hard = soft > 0;
            _reg = (_reg << 1) | (hard ? 1UL : 0);
            switch (_state)
            {
                case State.Hunt:
                    if (BitOperations.PopCount((_reg & StartMask) ^ StartPattern) <= 2)
                    {
                        Begin();
                        _state = State.Header;
                        _count = 0;
                    }
                    else if (BitOperations.PopCount((_reg & SyncMask) ^ SyncPattern) <= 1)
                    {
                        // Joined late: this was a sync data frame.
                        Begin();
                        _start -= (long)(DStar.FrameBits * receiver._sps);
                        _state = State.Voice;
                        _goodSyncs = 1;
                        _frames = 1;
                        _k = 1;
                        _bit = 0;
                    }

                    break;

                case State.Header:
                    _soft[_count++] = soft;
                    if (_count == DStar.HeaderBits)
                    {
                        var bytes = DStar.DecodeHeader(_soft, out _corrected);
                        _header = DStarHeader.Parse(bytes);
                        _state = State.Voice;
                        _bit = 0;
                        _k = 0;
                    }

                    break;

                case State.Voice:
                    Voice();
                    break;
            }
        }

        private void Begin()
        {
            _header = null;
            _slow = new DStarSlowData();
            _frames = 0;
            _goodSyncs = 0;
            _missed = 0;
            _corrected = 0;
            _start = receiver._sample;
        }

        private void Voice()
        {
            if (BitOperations.PopCount((_reg & EndMask) ^ EndPattern) <= 3)
            {
                Finish(DStarEnd.EndPattern);
                return;
            }

            if (++_bit < DStar.FrameBits)
            {
                // Slipped a bit or two: a clean data sync where none was expected puts the frames right.
                if (_missed > 0 && _bit >= DStar.VoiceBits && BitOperations.PopCount((_reg & SyncMask) ^ SyncPattern) <= 1)
                {
                    _bit = 0;
                    _k = 1;
                    _frames++;
                    _missed = 0;
                    _goodSyncs++;
                    _slow.Sync();
                }

                return;
            }

            _bit = 0;
            _frames++;
            var data = (uint)(_reg & SyncMask);
            if (_k == 0)
            {
                if (BitOperations.PopCount(data ^ SyncPattern) <= 4)
                {
                    _goodSyncs++;
                    _missed = 0;
                    _slow.Sync();
                }
                else if (_goodSyncs == 0 && _header is null)
                {
                    // A false frame sync, or a header lost to noise with nothing after it.
                    _state = State.Hunt;
                    return;
                }
                else if (++_missed >= 2)
                {
                    Finish(DStarEnd.LostSync);
                    return;
                }
                else
                {
                    _slow.Sync();
                }
            }
            else
            {
                // The 24 bits as sent: three bytes, each least significant bit first.
                Span<byte> three = stackalloc byte[3];
                for (var i = 0; i < 24; i++)
                {
                    if (((data >> (23 - i)) & 1) != 0)
                    {
                        three[i / 8] |= (byte)(1 << (i % 8));
                    }
                }

                _slow.Add(three);
            }

            _k = (_k + 1) % DStar.SuperFrame;
        }

        public void Finish(DStarEnd end)
        {
            if (_state == State.Hunt)
            {
                return;
            }

            var wasHeader = _state == State.Header;
            _state = State.Hunt;
            _reg = 0;
            if (wasHeader)
            {
                return;
            }

            _slow.End();
            var header = _header ?? _slow.Header;
            if (header is null && _goodSyncs < 2)
            {
                return;
            }

            receiver.Found++;
            var source = _header is not null ? DStarHeaderSource.Radio : _slow.Header is not null ? DStarHeaderSource.SlowData : DStarHeaderSource.None;
            receiver.Report(new DStarTransmission(header, source, _header is not null ? _corrected : 0, _slow.Message, _slow.MessageComplete,
                [.. _slow.GpsLines], _frames, end, inverted, _start, receiver._sample, receiver.CurrentSnrDb));
        }
    }
}
