using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Paging;

/// <summary>
/// One page heard: the pager's identity (capcode), the function bits, the message payload words
/// (null where a codeword could not be corrected), how many bits were corrected, the rate, and
/// whether the transmission came with the frequency sense inverted.
/// </summary>
public sealed record PocsagPage(int Capcode, int Function, IReadOnlyList<uint?> Words, int CorrectedBits, int BitRate, bool Inverted,
    long StartSample, long EndSample, double? SnrDb = null)
{
    /// <summary>Message codewords that could not be corrected.</summary>
    public int BadWords => Words.Count(w => w is null);
}

/// <summary>
/// POCSAG from narrowband FM I/Q: channel filter, FM discriminator, audio low-pass, then one bit
/// clock per rate (512, 1200, 2400 bit/s), each with its own codeword reader. A transmission's
/// preamble is long (576 bits or more) and its pages can run for seconds, so each rate has a real
/// clock: a moving average over one bit (the matched filter for NRZ), a decision threshold that
/// follows the two frequency levels (a tuning error moves both), and a Gardner timing loop on that
/// average (at a transition the value half a bit before the decision is zero when the decisions are
/// on time; a loop pulled by zero crossings instead could rest sampling on the transitions, where
/// its pushes cancel). Batches are found by their synchronization word (up to two bit errors,
/// either polarity).
/// </summary>
public sealed class PocsagReceiver
{
    /// <summary>The carrier counts as present at this many times the noise floor.</summary>
    private const double OnRatio = 3;

    private readonly double _rate;
    private readonly float[] _iqTaps;
    private readonly float[] _iqHistory;
    private int _iqPos;
    private readonly float[] _taps;
    private readonly float[] _history;
    private int _pos;
    private readonly double _powerAlpha;
    private double _power, _noiseFloor = -1, _burstPower;
    private int _settle;
    private long _burstSamples;
    private bool _on;
    private float _prevI = 1, _prevQ;
    private readonly RateReader[] _readers;
    private long _sample;

    public PocsagReceiver(double sampleRate, IReadOnlyList<int>? bitRates = null)
    {
        if (sampleRate < 9600)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "POCSAG needs at least 9.6 kHz.");
        }

        _rate = sampleRate;

        // ±7 kHz before the discriminator: ±4.5 kHz deviation plus the 2400 bit/s sidebands.
        _iqTaps = FirDesign.LowPass(FirDesign.TapsForTransition(2000 / sampleRate), 7000 / sampleRate);
        _iqHistory = new float[_iqTaps.Length * 2];

        // Audio to 2.4 kHz (the main lobe of 2400 bit/s NRZ); each rate's moving average does the rest.
        _taps = FirDesign.LowPass(FirDesign.TapsForTransition(1200 / sampleRate), 3000 / sampleRate);
        _history = new float[_taps.Length];
        _powerAlpha = 1 - Math.Exp(-1 / (0.002 * sampleRate));
        _readers = [.. (bitRates ?? Pocsag.BitRates).Select(r => new RateReader(this, r, sampleRate / r))];
    }

    public double SampleRate => _rate;

    public long Samples => _sample;

    /// <summary>A carrier is up.</summary>
    public bool Busy => _on;

    /// <summary>Some rate is reading batches.</summary>
    public bool InTransmission => _readers.Any(r => r.InBatch);

    /// <summary>Transmissions found (a synchronization word that a credible batch followed).</summary>
    public long Transmissions { get; private set; }

    /// <summary>Carrier over noise in the channel during the last transmission, dB; null before the first.</summary>
    public double? SnrDb { get; private set; }

    private List<PocsagPage>? _output;

    /// <summary>Processes interleaved I/Q; pages are added to <paramref name="pages"/> once their transmission is known to be real.</summary>
    public void Process(ReadOnlySpan<float> iq, List<PocsagPage> pages)
    {
        _output = pages;
        var n = iq.Length / 2;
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

            _history[_pos] = (float)hz;
            double y = 0;
            var p = _pos;
            for (var t = 0; t < _taps.Length; t++)
            {
                y += _taps[t] * _history[p];
                p = p == 0 ? _taps.Length - 1 : p - 1;
            }

            _pos = _pos + 1 == _taps.Length ? 0 : _pos + 1;
            foreach (var r in _readers)
            {
                r.Add(y, _sample);
            }

            _sample++;
        }

        _output = null;
    }

    /// <summary>Input ended: pages of a credible transmission in progress are released.</summary>
    public void Flush(List<PocsagPage> pages)
    {
        _output = pages;
        foreach (var r in _readers)
        {
            r.End();
        }

        _output = null;
    }

    private void Emit(PocsagPage page) => _output?.Add(page);

    /// <summary>Carrier over noise of the transmission going on now, dB.</summary>
    private double BurstSnrDb => 10 * Math.Log10(Math.Max(1e-3, (_burstPower - _noiseFloor) / _noiseFloor));

    private double? PageSnrDb => _on ? BurstSnrDb : SnrDb;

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

    /// <summary>Bit clock, slicer and codeword reader for one rate.</summary>
    private sealed class RateReader
    {
        /// <summary>Timing step per bit at full timing error, in bits.</summary>
        private const double TimingGain = 0.015;

        /// <summary>Per bit: how fast the level trackers follow the signal, and how fast they close in when one level is missing.</summary>
        private const double LevelAlpha = 0.05;
        private const double LevelLeak = 0.004;

        /// <summary>
        /// Codewords in a batch that must check with no correction before its transmission counts. A
        /// random word passes unchanged about once in 2000, so three is beyond chance; a wrong sync
        /// in noise turns up about every quarter hour per channel.
        /// </summary>
        private const int CleanWordsNeeded = 3;

        private readonly PocsagReceiver _owner;
        private readonly int _bitRate;
        private readonly double _samplesPerBit;
        private readonly float[] _box;
        private int _boxPos;
        private double _sum;
        private double _next;
        private double _prevD, _mid;
        private bool _midTaken;
        private double _hi = 1000, _lo = -1000;

        /// <summary>Bits to wait after a sync match with errors for a closer one.</summary>
        private const int SyncLookahead = 4;

        private uint _search;
        private int _candidate = -1, _candidateDistance;
        private bool _candidateInverted;
        private bool _inBatch;
        private bool _inverted;
        private uint _word;
        private int _wordBits;
        private int _wordIndex;
        private int _cleanInBatch;
        private bool _credible;
        private int _consecutiveBad;
        private readonly List<PocsagPage> _held = [];

        private int _capcode = -1, _function;
        private readonly List<uint?> _words = [];
        private int _corrected;
        private long _start;

        public RateReader(PocsagReceiver owner, int bitRate, double samplesPerBit)
        {
            _owner = owner;
            _bitRate = bitRate;
            _samplesPerBit = samplesPerBit;
            _box = new float[Math.Max(1, (int)Math.Round(samplesPerBit))];
            _next = samplesPerBit;
        }

        public bool InBatch => _inBatch;

        public void Add(double y, long sample)
        {
            _sum += y - _box[_boxPos];
            _box[_boxPos] = (float)y;
            _boxPos = _boxPos + 1 == _box.Length ? 0 : _boxPos + 1;
            var v = _sum / _box.Length;
            var d = v - ((_hi + _lo) / 2);

            if (!_midTaken && sample + 0.5 >= _next - (_samplesPerBit / 2))
            {
                _mid = d;
                _midTaken = true;
            }

            if (sample + 0.5 < _next)
            {
                return;
            }

            // Gardner: at a transition the value half a bit back should be zero; its sign says
            // whether the decisions come early or late.
            var half = Math.Max(1, (_hi - _lo) / 2);
            var error = Math.Clamp(_mid * (_prevD - d) / (half * half), -1, 1);
            _prevD = d;
            _midTaken = false;
            _next += _samplesPerBit + (TimingGain * _samplesPerBit * error);
            if (d >= 0)
            {
                _hi += LevelAlpha * (v - _hi);
                _lo += LevelLeak * (_hi - _lo);
            }
            else
            {
                _lo += LevelAlpha * (v - _lo);
                _hi -= LevelLeak * (_hi - _lo);
            }

            // Binary 1 is the lower frequency.
            Bit(d < 0, sample);
        }

        private void Bit(bool raw, long sample)
        {
            _search = (_search << 1) | (raw ? 1u : 0u);

            // Searched while no batch is open, and also while the open one has not yet shown a
            // single clean codeword: a false match in the noise just before a transmission would
            // otherwise hide its real first sync word.
            if (!_inBatch || (!_credible && _cleanInBatch == 0))
            {
                // A match with errors may be the preamble running into the sync word a bit or two
                // early: wait a few bits for a closer one before committing.
                var normal = BitOperations.PopCount(_search ^ Pocsag.SyncWord);
                var inverted = BitOperations.PopCount(_search ^ ~Pocsag.SyncWord);
                var distance = Math.Min(normal, inverted);
                if (distance <= 2 && (_candidate < 0 || distance < _candidateDistance))
                {
                    _candidate = 0;
                    _candidateDistance = distance;
                    _candidateInverted = inverted < normal;
                }
                else if (_candidate >= 0)
                {
                    _candidate++;
                }

                if (_candidate >= 0 && (_candidateDistance == 0 || _candidate == SyncLookahead))
                {
                    var extra = _candidate;
                    Begin(_candidateInverted);
                    var mask = extra == 0 ? 0u : (1u << extra) - 1;
                    _word = (_search ^ (_inverted ? uint.MaxValue : 0u)) & mask;
                    _wordBits = extra;
                    return;
                }

                if (!_inBatch)
                {
                    return;
                }
            }

            _word = (_word << 1) | ((raw ^ _inverted) ? 1u : 0u);
            if (++_wordBits == 32)
            {
                _wordBits = 0;
                Word(_word, sample);
                _word = 0;
            }
        }

        private void Begin(bool inverted)
        {
            _inBatch = true;
            _candidate = -1;
            _inverted = inverted;
            _wordBits = 0;
            _word = 0;
            _wordIndex = 0;
            _cleanInBatch = 0;
            _credible = false;
            _consecutiveBad = 0;
            _held.Clear();
        }

        private void Word(uint w, long sample)
        {
            if (_wordIndex == Pocsag.WordsPerBatch)
            {
                // A batch has ended: it vouches for the transmission, or ends it.
                Vouch();
                if (BitOperations.PopCount(w ^ Pocsag.SyncWord) <= (_credible ? 4 : 2))
                {
                    _wordIndex = 0;
                    _cleanInBatch = 0;
                    return;
                }

                End();
                return;
            }

            var frame = _wordIndex / 2;
            _wordIndex++;
            if (!Pocsag.TryCorrect(w, out var c, out var bits))
            {
                if (_capcode >= 0)
                {
                    _words.Add(null);
                    if (++_consecutiveBad >= 2)
                    {
                        // M.584 §2.5.1: two indecipherable codewords in a row end the message.
                        _words.RemoveRange(_words.Count - 2, 2);
                        Finish(sample);
                    }
                }

                return;
            }

            _consecutiveBad = 0;
            if (bits == 0)
            {
                _cleanInBatch++;
            }

            if (c == Pocsag.IdleWord)
            {
                Finish(sample);
            }
            else if ((c >> 31) == 0)
            {
                Finish(sample);
                _capcode = (int)(((c >> 13) & 0x3FFFF) << 3) | frame;
                _function = (int)((c >> 11) & 3);
                _corrected = bits;
                _start = sample - (long)(32 * _samplesPerBit);
            }
            else if (_capcode >= 0)
            {
                _words.Add((c >> 11) & 0xFFFFF);
                _corrected += bits;
            }
        }

        private void Vouch()
        {
            if (!_credible && _cleanInBatch >= CleanWordsNeeded)
            {
                _credible = true;
                _owner.Transmissions++;
            }

            if (_credible)
            {
                foreach (var p in _held)
                {
                    _owner.Emit(p);
                }

                _held.Clear();
            }
        }

        private void Finish(long sample)
        {
            if (_capcode >= 0)
            {
                // Trailing unreadable words are dropped: they may be what followed the message.
                while (_words.Count > 0 && _words[^1] is null)
                {
                    _words.RemoveAt(_words.Count - 1);
                }

                _held.Add(new PocsagPage(_capcode, _function, [.. _words], _corrected, _bitRate, _inverted, _start, sample, _owner.PageSnrDb));
            }

            _capcode = -1;
            _words.Clear();
            _corrected = 0;
            _consecutiveBad = 0;
            if (_credible)
            {
                Vouch();
            }
        }

        /// <summary>The transmission ended (no sync word where one was due, or no more input).</summary>
        public void End()
        {
            if (!_inBatch)
            {
                return;
            }

            Finish(_owner._sample);
            Vouch();
            _held.Clear();
            _inBatch = false;
            _candidate = -1;
            _search = 0;
        }
    }
}
