using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Ais;

/// <summary>
/// Makes what an AIS transmitter sends, for tests and the simulator: message → HDLC packet →
/// NRZI → Gaussian-filtered frequency pulses (BT 0.4) → phase-continuous FM at ±2400 Hz, as
/// complex baseband centred on the channel.
/// </summary>
public static class GmskEncoder
{
    /// <summary>Interleaved I/Q of one packet, unit amplitude.</summary>
    public static float[] Encode(ReadOnlySpan<byte> message, double sampleRate, double bt = AisLink.TransmitBt, double phase = 0)
    {
        var line = AisLink.Nrzi(AisLink.Packet(message));
        var sps = sampleRate / AisLink.BitRate;
        var n = (int)Math.Ceiling(line.Length * sps);

        // Rectangular NRZ frequency pulses, then the Gaussian filter (spanning ±2 bits).
        var nrz = new double[n];
        for (var i = 0; i < n; i++)
        {
            nrz[i] = line[Math.Min(line.Length - 1, (int)(i / sps))] ? 1 : -1;
        }

        var b = bt * AisLink.BitRate;
        var half = (int)Math.Ceiling(2 * sps);
        var g = new double[(2 * half) + 1];
        for (var k = -half; k <= half; k++)
        {
            var t = k / sampleRate;
            g[k + half] = Math.Exp(-2 * Math.PI * Math.PI * b * b * t * t / Math.Log(2));
        }

        var sum = g.Sum();
        var iq = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            double f = 0;
            for (var k = -half; k <= half; k++)
            {
                var j = Math.Clamp(i - k, 0, n - 1);
                f += g[k + half] * nrz[j];
            }

            phase += 2 * Math.PI * AisLink.DeviationHz * (f / sum) / sampleRate;
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }
}

/// <summary>
/// Receives AIS packets from the I/Q of one channel: a channel low-pass (±8.5 kHz, room for
/// ±2 kHz of tuning error), FM discriminator, low-pass, removal of the DC a tuning error leaves,
/// then one slicer per sample phase of the bit (about five at 48 kHz), each with its own NRZI
/// decoder and HDLC deframer. AIS stations time their bursts from GNSS and a packet lasts at
/// most 27 ms, so a fixed bit clock per phase holds for the whole packet; the phase nearest the
/// bit centres wins, and a packet decoded by several is reported once.
/// The DC is measured only while a burst's power stands over the noise floor. Over the first
/// 20 bits after the burst is seen (inside the 24-bit training sequence, whose NRZI levels repeat
/// every 4 bits) it is the mean of the last 4 bits, which the training pattern does not bias; after
/// that it follows slowly, and between bursts, where the discriminator gives only noise, it is held.
/// </summary>
public sealed class AisReceiver
{
    /// <summary>A burst is on while its power over two bits is this many times the noise floor (4 dB).</summary>
    private const double OnRatio = 2.5;

    private readonly double _rate;
    private readonly double _sps;
    private readonly float[] _channelTaps;
    private readonly float[] _historyI, _historyQ;
    private int _channelPos;
    private readonly float[] _taps;
    private readonly float[] _history;
    private int _historyPos;
    private float _prevI = 1, _prevQ;
    private readonly double _slowAlpha, _powerAlpha;
    private readonly double[] _box;
    private int _boxPos, _boxFill;
    private double _boxSum;
    private readonly int _trainingSamples, _hangoverSamples;
    private double _dc;
    private double _prev;
    private readonly Slicer[] _slicers;
    private long _sample;
    private readonly List<(long End, ulong Hash)> _recent = [];
    private double _power, _noiseFloor = -1, _burstPower;
    private int _burstAge, _quiet, _settle;
    private bool _decodedThisBurst;
    private readonly int _shortestPacketSamples;
    private readonly int _maxBurstSamples;

    public AisReceiver(double sampleRate)
    {
        if (sampleRate < 2.5 * AisLink.BitRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "AIS needs at least 24 kHz.");
        }

        _rate = sampleRate;
        _sps = sampleRate / AisLink.BitRate;

        // Channel filter before the discriminator: the GMSK signal is about ±6 kHz wide; the
        // discriminator's output noise grows with the noise it is given, so keep only what is needed.
        var channelCutoff = Math.Min(8_500, (sampleRate / 2) - 2_000);
        _channelTaps = FirDesign.LowPass(FirDesign.TapsForTransition(4_000 / sampleRate) | 1, channelCutoff / sampleRate);
        _historyI = new float[_channelTaps.Length];
        _historyQ = new float[_channelTaps.Length];

        // Post-discriminator low-pass: GMSK at 9600 bit/s keeps its energy under about 5 kHz.
        var cutoff = Math.Min(6_000, (sampleRate / 2) - 1_000);
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(3_000 / sampleRate) | 1, cutoff / sampleRate);
        _history = new float[_taps.Length];

        _box = new double[Math.Max(4, (int)Math.Round(4 * _sps))];
        _slowAlpha = 1 - Math.Exp(-1 / (300 * _sps));
        _powerAlpha = 1 - Math.Exp(-1 / (2 * _sps));
        _trainingSamples = (int)(20 * _sps);
        _hangoverSamples = (int)(4 * _sps);
        _maxBurstSamples = (int)(0.15 * sampleRate);

        // Training, two flags, the shortest message and the FCS.
        _shortestPacketSamples = (int)((AisLink.TrainingBits + 16 + AisLink.MinMessageBits + 16) * _sps);

        var phases = Math.Max(3, (int)Math.Round(_sps));
        _slicers = new Slicer[phases];
        for (var p = 0; p < phases; p++)
        {
            _slicers[p] = new Slicer(p * _sps / phases, _sps);
        }
    }

    public double SampleRate => _rate;

    /// <summary>Samples processed since the start or the last reset.</summary>
    public long Samples => _sample;

    /// <summary>A burst is on the channel.</summary>
    public bool Busy => _burstAge > 0;

    /// <summary>Packets heard (a flag-delimited frame of a plausible length while a burst was on) that no phase decoded.</summary>
    public long BadFrames { get; private set; }

    /// <summary>Power of the last packet decoded over the noise between packets, dB, in the ±8.5 kHz channel filter.</summary>
    public double? SnrDb { get; private set; }

    /// <summary>Adds received I/Q (interleaved); packets that checked are added to <paramref name="packets"/>.</summary>
    public void Process(ReadOnlySpan<float> iq, List<AisPacket> packets)
    {
        for (var i = 0; i + 1 < iq.Length; i += 2)
        {
            _historyI[_channelPos] = iq[i];
            _historyQ[_channelPos] = iq[i + 1];
            _channelPos = _channelPos + 1 == _historyI.Length ? 0 : _channelPos + 1;
            float re = 0, im = 0;
            var c = _channelPos;
            for (var k = 0; k < _channelTaps.Length; k++)
            {
                re += _channelTaps[k] * _historyI[c];
                im += _channelTaps[k] * _historyQ[c];
                c = c + 1 == _historyI.Length ? 0 : c + 1;
            }

            TrackPower((re * re) + (im * im));

            // Discriminator: angle between successive samples, in Hz.
            var dRe = (re * _prevI) + (im * _prevQ);
            var dIm = (im * _prevI) - (re * _prevQ);
            _prevI = re;
            _prevQ = im;
            var hz = (float)(Math.Atan2(dIm, dRe) * _rate / (2 * Math.PI));

            _history[_historyPos] = hz;
            _historyPos = _historyPos + 1 == _history.Length ? 0 : _historyPos + 1;
            double y = 0;
            var h = _historyPos;
            for (var k = 0; k < _taps.Length; k++)
            {
                y += _taps[k] * _history[h];
                h = h + 1 == _history.Length ? 0 : h + 1;
            }

            if (_burstAge > 0 && _burstAge < _trainingSamples)
            {
                // Mean of the last 4 bits: one period of the training sequence's levels.
                if (_burstAge == 1)
                {
                    _boxFill = 0;
                    _boxSum = 0;
                }

                if (_boxFill == _box.Length)
                {
                    _boxSum -= _box[_boxPos];
                }
                else
                {
                    _boxFill++;
                }

                _box[_boxPos] = y;
                _boxSum += y;
                _boxPos = _boxPos + 1 == _box.Length ? 0 : _boxPos + 1;
                _dc = _boxSum / _boxFill;
            }
            else if (_burstAge > 0)
            {
                _dc += _slowAlpha * (y - _dc);
            }

            var v = y - _dc;
            foreach (var s in _slicers)
            {
                if (s.Next(_sample, _prev, v) is { } bit && s.Deframer.Add(bit, _sample) is { } packet)
                {
                    Report(packet, packets);
                }
            }

            _prev = v;
            _sample++;
        }
    }

    /// <summary>Follows the noise floor (the median of the power between bursts) and whether a burst stands over it.</summary>
    private void TrackPower(double p)
    {
        _power += _powerAlpha * (p - _power);
        if (_noiseFloor < 0)
        {
            // Let the power average settle (eight bits) before taking it as the first noise floor.
            if (++_settle >= 8 * _sps)
            {
                _noiseFloor = Math.Max(_power, 1e-12);
            }

            return;
        }

        var on = _power > OnRatio * _noiseFloor;
        if (on)
        {
            _quiet = 0;
            if (_burstAge == 0 || (_burstAge < _trainingSamples * 3 && _power > 4 * _burstPower))
            {
                // A new burst, or a real one starting inside a stretch the noise had already raised
                // over the threshold: its training sequence starts now.
                _burstAge = 0;
                _burstPower = _power;
                _decodedThisBurst = false;
            }

            _burstAge++;
            _burstPower += 0.01 * (_power - _burstPower);
            if (_burstAge > _maxBurstSamples)
            {
                // Longer than any AIS burst (five slots): a carrier or a raised noise floor, not a packet.
                _noiseFloor *= _power > _noiseFloor ? 1.001 : 0.999;
            }
        }
        else
        {
            // The median of the noise power: steps up when above it, down when below.
            _noiseFloor = Math.Max(1e-12, _noiseFloor * (_power > _noiseFloor ? 1.002 : 0.998));
            if (_burstAge > 0 && ++_quiet > _hangoverSamples)
            {
                if (_burstAge >= _shortestPacketSamples && !_decodedThisBurst)
                {
                    BadFrames++;
                }

                _burstAge = 0;
                _decodedThisBurst = false;
            }
        }
    }

    private void Report(AisPacket packet, List<AisPacket> packets)
    {
        var hash = Hash(packet.Message);
        _recent.RemoveAll(r => packet.EndSample - r.End > 4 * _sps * 8);
        if (_recent.Any(r => r.Hash == hash))
        {
            return;
        }

        _recent.Add((packet.EndSample, hash));
        _decodedThisBurst = true;
        SnrDb = 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor));
        packets.Add(packet);
    }

    private static ulong Hash(byte[] octets)
    {
        var h = 14695981039346656037UL;
        foreach (var o in octets)
        {
            h = (h ^ o) * 1099511628211UL;
        }

        return h ^ (ulong)octets.Length;
    }

    public void Reset()
    {
        Array.Clear(_history);
        Array.Clear(_historyI);
        Array.Clear(_historyQ);
        _noiseFloor = -1;
        _settle = 0;
        _power = 0;
        _burstAge = 0;
        _dc = 0;
        _prev = 0;
        _prevI = 1;
        _prevQ = 0;
        _recent.Clear();
        foreach (var s in _slicers)
        {
            s.Reset(_sample);
        }
    }

    /// <summary>Samples the discriminator at one phase of the bit, then NRZI-decodes.</summary>
    private sealed class Slicer(double phase, double sps)
    {
        private readonly double _offset = phase;
        private double _next = phase;
        private bool _level;

        public AisDeframer Deframer { get; } = new();

        /// <summary>The decoded bit when a bit's sampling instant falls between the previous sample and this one.</summary>
        public bool? Next(long sample, double previous, double current)
        {
            if (sample < _next)
            {
                return null;
            }

            // Linear interpolation at the instant.
            var frac = 1 - (sample - _next);
            var value = previous + ((current - previous) * Math.Clamp(frac, 0, 1));
            _next += sps;
            var level = value > 0;
            var bit = level == _level;
            _level = level;
            return bit;
        }

        public void Reset(long sample)
        {
            _next = sample + _offset;
            _level = false;
            Deframer.Reset();
        }
    }
}
