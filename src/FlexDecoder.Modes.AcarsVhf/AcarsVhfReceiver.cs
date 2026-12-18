using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.AcarsVhf;

/// <summary>A block heard: the octets after SOH through DEL, with where it lay in the input.</summary>
/// <param name="CorrectedBits">Bits put right from the parity errors and the BCS (0–2).</param>
/// <param name="SnrDb">Carrier over noise in the channel while the block was sent, dB.</param>
public sealed record AcarsVhfBlock(byte[] Octets, long StartSample, long EndSample, bool CrcOk, int CorrectedBits, AcarsBitCoding Coding, double? SnrDb = null);

/// <summary>
/// VHF ACARS from AM I/Q: channel filter, envelope detector, carrier (DC) removal, the MSK audio
/// mixed down from 1800 Hz and low-passed, then a differential detector over one bit (the phase
/// turns +90° in a 2400 Hz bit and −90° in a 1200 Hz bit). Under the differential codings the
/// bits are read from the phase itself, as a coherent MSK receiver would.
/// Eight slicers sample it at fixed phases of the bit; behind each, one deframer per bit coding
/// looks for "+*" SYN SYN SOH in either polarity and then reads characters to ETX/ETB, the BCS and
/// DEL. A block whose BCS fails is put right if flipping one bit in each of up to two characters
/// with bad parity makes it check. Copies of the same block are reported once.
/// </summary>
public sealed class AcarsVhfReceiver
{
    private const int Phases = 8;

    /// <summary>The carrier counts as present at this many times the noise floor.</summary>
    private const double OnRatio = 3;

    private readonly double _rate;
    private readonly float[] _channelTaps;
    private readonly float[] _channelHistory;
    private int _channelPos;
    private readonly float[] _audioTaps;
    private readonly float[] _audioHistory;
    private int _audioPos;
    private readonly double _dcAlpha;
    private readonly double _powerAlpha;
    private readonly double _mixStep;
    private double _mixPhase;
    private double _dc, _power, _noiseFloor = -1, _burstPower;
    private int _settle;
    private long _burstSamples;
    private bool _on;
    private readonly int _delay;
    private readonly (float Re, float Im)[] _ring;
    private int _ringPos;
    private readonly Slicer[] _slicers;
    private readonly List<(AcarsVhfBlock Block, long Due)> _pending = [];
    private readonly long _holdSamples;
    private readonly long _sameBlockSamples;
    private long _sample;

    public AcarsVhfReceiver(double sampleRate)
    {
        if (sampleRate < 9600)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "VHF ACARS needs at least 9.6 kHz.");
        }

        _rate = sampleRate;

        // ±6.5 kHz before the envelope: the AM sidebands reach ±3.6 kHz, plus an aircraft's tuning error.
        _channelTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate), Math.Min(6500, (sampleRate / 2) - 1000) / sampleRate);
        _channelHistory = new float[_channelTaps.Length * 2];

        // The MSK main lobe is 1800 ± 1800 Hz; most of its energy lies within ±1200 Hz.
        _audioTaps = FirDesign.LowPass(FirDesign.TapsForTransition(800 / sampleRate), 1600 / sampleRate);
        _audioHistory = new float[_audioTaps.Length * 2];

        _dcAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _powerAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _mixStep = 2 * Math.PI * AcarsVhfLink.CentreHz / sampleRate;
        var samplesPerBit = sampleRate / AcarsVhfLink.BitRate;
        _delay = Math.Max(1, (int)Math.Round(samplesPerBit));
        _ring = new (float, float)[_delay];
        _slicers = [.. Enumerable.Range(0, Phases).Select(k => new Slicer(this, samplesPerBit, k * samplesPerBit / Phases))];
        _holdSamples = (long)(0.05 * sampleRate);
        _sameBlockSamples = (long)(4 * samplesPerBit);
    }

    public double SampleRate => _rate;

    public long Samples => _sample;

    /// <summary>A carrier is up.</summary>
    public bool Busy => _on;

    /// <summary>Distinct blocks framed (sync, characters to ETX or ETB, BCS), whether or not they checked.</summary>
    public long Blocks { get; private set; }

    /// <summary>Carrier over noise in the channel during the last transmission, dB; null before the first.</summary>
    public double? SnrDb { get; private set; }

    /// <summary>Processes interleaved I/Q; blocks are added to <paramref name="blocks"/> shortly after they end.</summary>
    public void Process(ReadOnlySpan<float> iq, List<AcarsVhfBlock> blocks)
    {
        var n = iq.Length / 2;
        var ct = _channelTaps;
        var cl = ct.Length;
        var at = _audioTaps;
        var al = at.Length;
        for (var k = 0; k < n; k++)
        {
            // Channel filter.
            _channelHistory[_channelPos] = iq[2 * k];
            _channelHistory[_channelPos + cl] = iq[(2 * k) + 1];
            float i = 0, q = 0;
            var p = _channelPos;
            for (var t = 0; t < cl; t++)
            {
                i += ct[t] * _channelHistory[p];
                q += ct[t] * _channelHistory[p + cl];
                p = p == 0 ? cl - 1 : p - 1;
            }

            _channelPos = _channelPos + 1 == cl ? 0 : _channelPos + 1;
            var power = (i * i) + (q * q);
            Level(power);

            // Envelope, carrier removed, mixed down from 1800 Hz.
            var envelope = Math.Sqrt(power);
            _dc += (envelope - _dc) * _dcAlpha;
            var audio = envelope - _dc;
            _mixPhase += _mixStep;
            if (_mixPhase > Math.PI)
            {
                _mixPhase -= 2 * Math.PI;
            }

            _audioHistory[_audioPos] = (float)(audio * Math.Cos(_mixPhase));
            _audioHistory[_audioPos + al] = (float)(-audio * Math.Sin(_mixPhase));
            float zr = 0, zi = 0;
            p = _audioPos;
            for (var t = 0; t < al; t++)
            {
                zr += at[t] * _audioHistory[p];
                zi += at[t] * _audioHistory[p + al];
                p = p == 0 ? al - 1 : p - 1;
            }

            _audioPos = _audioPos + 1 == al ? 0 : _audioPos + 1;

            // Phase turn over one bit: Im(z[n] · conj(z[n − T])), normalised.
            var (or, oi) = _ring[_ringPos];
            _ring[_ringPos] = (zr, zi);
            _ringPos = _ringPos + 1 == _delay ? 0 : _ringPos + 1;
            var im = (zi * or) - (zr * oi);
            var mag = Math.Sqrt(((zr * zr) + (zi * zi)) * ((or * or) + (oi * oi)));
            var soft = mag > 1e-20 ? im / mag : 0;

            foreach (var slicer in _slicers)
            {
                slicer.Sample(_sample, zr, zi, soft > 0);
            }

            _sample++;
        }

        Release(blocks, all: false);
    }

    /// <summary>Input ended: blocks held back are released, blocks being read are dropped.</summary>
    public void Flush(List<AcarsVhfBlock> blocks)
    {
        Release(blocks, all: true);
        foreach (var s in _slicers)
        {
            s.Reset(_sample);
        }
    }

    private void Offer(AcarsVhfBlock block)
    {
        for (var j = 0; j < _pending.Count; j++)
        {
            var other = _pending[j].Block;
            if (Math.Abs(other.EndSample - block.EndSample) <= _sameBlockSamples)
            {
                if (Score(block) > Score(other))
                {
                    _pending[j] = (block, _pending[j].Due);
                }

                return;
            }
        }

        Blocks++;
        _pending.Add((block, _sample + _holdSamples));
    }

    private static int Score(AcarsVhfBlock b) => (b.CrcOk ? 100 : 0) - b.CorrectedBits;

    private void Release(List<AcarsVhfBlock> blocks, bool all)
    {
        for (var j = 0; j < _pending.Count;)
        {
            if (all || _pending[j].Due <= _sample)
            {
                blocks.Add(_pending[j].Block);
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

    /// <summary>Carrier power against a slowly tracked noise floor, for <see cref="Busy"/> and the SNR shown.</summary>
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

    /// <summary>One sampling phase of the bit, with a deframer for each bit coding.</summary>
    private sealed class Slicer
    {
        private readonly double _step;
        private readonly double _offset;
        private double _next;
        private readonly Deframer[] _deframers;

        public Slicer(AcarsVhfReceiver owner, double samplesPerBit, double offset)
        {
            _step = samplesPerBit;
            _offset = offset;
            _next = offset;
            _deframers = [.. Enum.GetValues<AcarsBitCoding>().Select(c => new Deframer(owner, c))];
        }

        public void Sample(long sample, float zr, float zi, bool high)
        {
            if (sample + 0.5 < _next)
            {
                return;
            }

            _next += _step;
            foreach (var d in _deframers)
            {
                d.Add(zr, zi, high, sample);
            }
        }

        public void Reset(long sample)
        {
            _next = sample + _offset;
            foreach (var d in _deframers)
            {
                d.Reset();
            }
        }
    }

    /// <summary>Tones to bits under one coding, the sync search, and the characters of a block.</summary>
    private sealed class Deframer(AcarsVhfReceiver owner, AcarsBitCoding coding)
    {
        private const int SyncBits = 40;
        private const int MaxParityErrors = 16;
        private const int MaxBody = AcarsVhfLink.HeaderLength + 2 + AcarsVhfLink.MaxText;

        /// <summary>"+*" SYN SYN SOH as they arrive, the oldest bit in bit 0.</summary>
        private static readonly ulong Sync = Pattern();
        private const ulong Mask = (1UL << SyncBits) - 1;
        private const ulong StrictMask = Mask & ~0xFFFFUL;

        private ulong _register;
        private int _k;
        private double _refRe = 1, _refIm;
        private bool _reading;
        private bool _invert;
        private long _start;
        private int _bit;
        private int _octet;
        private readonly List<byte> _octets = [];
        private readonly List<int> _parityErrors = [];
        private int _trailer = -1;

        private static ulong Pattern()
        {
            byte[] sync = [AcarsVhfLink.WithParity('+'), AcarsVhfLink.WithParity('*'), AcarsVhfLink.Syn, AcarsVhfLink.Syn, AcarsVhfLink.Soh];
            ulong r = 0;
            foreach (var b in sync)
            {
                for (var i = 0; i < 8; i++)
                {
                    r = (r >> 1) | ((ulong)((b >> i) & 1) << (SyncBits - 1));
                }
            }

            return r;
        }

        public void Reset()
        {
            _reading = false;
            _register = 0;
            _k = 0;
        }

        /// <summary>
        /// One bit: the signal at the bit's end and the tone decision over it. Under the
        /// differential codings the data bit is read from the phase (the tone of each bit turns
        /// the phase ±90°, so after taking out a quarter turn per bit the phase sits on one of two
        /// opposite points, one per data value), against a reference phase that follows the
        /// decisions: a wrong decision then spoils one bit, not every bit after it.
        /// </summary>
        public void Add(float zr, float zi, bool high, long sample)
        {
            bool bit;
            if (coding == AcarsBitCoding.Direct)
            {
                bit = high;
            }
            else
            {
                // Rotate by ∓90° per bit: (−j)^k for Differential, (+j)^k for DifferentialInverted.
                var quarter = coding == AcarsBitCoding.Differential ? (4 - (_k & 3)) & 3 : _k & 3;
                _k++;
                var (wr, wi) = quarter switch
                {
                    0 => (zr, zi),
                    1 => (-zi, zr),
                    2 => (-zr, -zi),
                    _ => (zi, -zr),
                };
                var projection = (wr * _refRe) + (wi * _refIm);
                bit = projection > 0;

                // Follow the reference with the decision's sign taken out, magnitude normalised.
                var mag = Math.Sqrt((wr * wr) + (wi * wi));
                if (mag > 1e-20)
                {
                    var s = bit ? 1 : -1;
                    _refRe += 0.08 * ((s * wr / mag) - _refRe);
                    _refIm += 0.08 * ((s * wi / mag) - _refIm);
                    var rm = Math.Sqrt((_refRe * _refRe) + (_refIm * _refIm));
                    if (rm > 1e-9)
                    {
                        _refRe /= rm;
                        _refIm /= rm;
                    }
                }
            }

            if (!_reading)
            {
                _register = (_register >> 1) | ((bit ? 1UL : 0UL) << (SyncBits - 1));
                if (owner._on && (Matches(_register) || Matches(~_register & Mask)))
                {
                    _invert = !Matches(_register);
                    _reading = true;
                    _start = sample;
                    _bit = 0;
                    _octet = 0;
                    _octets.Clear();
                    _parityErrors.Clear();
                    _trailer = -1;
                }

                return;
            }

            if (bit != _invert)
            {
                _octet |= 1 << _bit;
            }

            if (++_bit < 8)
            {
                return;
            }

            var b = (byte)_octet;
            _bit = 0;
            _octet = 0;
            _octets.Add(b);
            if (_trailer < 0)
            {
                if (!AcarsVhfLink.ParityOk(b))
                {
                    _parityErrors.Add(_octets.Count - 1);
                    if (_parityErrors.Count > MaxParityErrors)
                    {
                        _reading = false;
                        return;
                    }
                }

                var c = b & 0x7F;
                if (_octets.Count > AcarsVhfLink.HeaderLength && c is AcarsVhfLink.Etx or AcarsVhfLink.Etb)
                {
                    _trailer = _octets.Count;
                }
                else if (_octets.Count >= MaxBody)
                {
                    _reading = false;
                }
            }
            else if (_octets.Count == _trailer + 3)
            {
                // BCS (2) and DEL read.
                _reading = false;
                Finish(sample);
            }
        }

        private static bool Matches(ulong r) =>
            (r & StrictMask) == (Sync & StrictMask)
            && System.Numerics.BitOperations.PopCount((r ^ Sync) & 0xFFFFUL) <= 3;

        private void Finish(long sample)
        {
            var octets = _octets.ToArray();
            octets[^1] = AcarsVhfLink.Del;
            var check = octets.AsSpan(0, octets.Length - 1);
            var ok = AcarsVhfLink.Kermit(check) == 0;
            var corrected = 0;
            if (!ok && _parityErrors.Count is 1 or 2)
            {
                corrected = Correct(octets, _parityErrors);
                ok = corrected > 0;
            }

            owner.Offer(new AcarsVhfBlock(octets, _start, sample, ok, corrected, coding, owner._on ? owner.BurstSnrDb : owner.SnrDb));
        }

        /// <summary>One bit flipped in each character with bad parity until the BCS checks: bits flipped, or 0.</summary>
        private static int Correct(byte[] octets, List<int> bad)
        {
            var span = octets.AsSpan(0, octets.Length - 1);
            if (bad.Count == 1)
            {
                for (var i = 0; i < 8; i++)
                {
                    octets[bad[0]] ^= (byte)(1 << i);
                    if (AcarsVhfLink.Kermit(span) == 0)
                    {
                        return 1;
                    }

                    octets[bad[0]] ^= (byte)(1 << i);
                }

                return 0;
            }

            for (var i = 0; i < 8; i++)
            {
                octets[bad[0]] ^= (byte)(1 << i);
                for (var j = 0; j < 8; j++)
                {
                    octets[bad[1]] ^= (byte)(1 << j);
                    if (AcarsVhfLink.Kermit(span) == 0)
                    {
                        return 2;
                    }

                    octets[bad[1]] ^= (byte)(1 << j);
                }

                octets[bad[0]] ^= (byte)(1 << i);
            }

            return 0;
        }
    }
}
