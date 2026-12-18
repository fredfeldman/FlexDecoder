using System.Text;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Pactor;

/// <summary>Something the receiver found.</summary>
/// <param name="Start">Input sample the burst starts at.</param>
/// <param name="Inverted">Received with the higher tone as 0 (PACTOR toggles polarity every cycle).</param>
public abstract record PactorEvent(long Start, bool Inverted);

/// <summary>A packet that passed its CRC.</summary>
/// <param name="Header">55 or AA: inverted with every new packet, so a repeat keeps its predecessor's.</param>
/// <param name="Copies">1, or the number of copies summed by memory ARQ before the CRC matched.</param>
/// <param name="Quality">Mean soft-decision magnitude, 0 (noise) to 1 (clean).</param>
public sealed record PactorFrame(long Start, bool Inverted, int Baud, byte Header, byte[] Data, PactorStatus Status, PactorCrc Crc, int Copies, double Quality)
    : PactorEvent(Start, Inverted)
{
    /// <summary>The characters carried, idle characters left out.</summary>
    public string Text => PactorText.Decode(Data, Status.Format);
}

/// <summary>
/// A call (synchronisation) packet: header and address at 100 Bd, six address bytes at 200 Bd.
/// No CRC protects it; it is accepted only as a callsign followed by fill or confirmed by the
/// 200 Bd copy.
/// </summary>
/// <param name="FastCopyMatches">The 200 Bd part matched the address (the called station then asks for 200 Bd).</param>
/// <param name="Reversed">The address was byte-reversed, as in the end-of-contact pattern.</param>
public sealed record PactorCall(long Start, bool Inverted, string Callsign, bool FastCopyMatches, bool Reversed) : PactorEvent(Start, Inverted);

/// <summary>A control signal sent back by the receiving station.</summary>
/// <param name="Index">0 = CS1 … 3 = CS4.</param>
/// <param name="Errors">Bits that differed from the pattern (0 or 1).</param>
public sealed record PactorControl(long Start, bool Inverted, int Index, int Errors) : PactorEvent(Start, Inverted)
{
    public string Name => $"CS{Index + 1}";
}

/// <summary>Text from a packet's data field.</summary>
public static class PactorText
{
    public static string Decode(ReadOnlySpan<byte> data, PactorDataFormat format)
    {
        IEnumerable<byte> chars = format switch
        {
            PactorDataFormat.Huffman => PactorHuffman.Decode([.. PactorProtocol.BitsLsbFirst(data.ToArray())]),
            PactorDataFormat.Ascii => data.ToArray(),
            _ => [],
        };
        var sb = new StringBuilder();
        foreach (var c in chars)
        {
            if (c != PactorHuffman.Idle)
            {
                sb.Append((char)c);
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// PACTOR-I listen mode on baseband I/Q: two non-coherent FSK demodulators (100 and 200 Bd,
/// 200 Hz shift, AFC on an averaged spectrum) keep a few seconds of soft decisions, and at
/// every sample the receiver asks whether a packet has just ended there, at either speed and
/// either polarity, as the published listen mode does: by CRC match. A packet whose CRC fails
/// is summed with the soft decisions one and two cycles earlier (memory ARQ: PACTOR repeats an
/// unacknowledged packet exactly one 1.25 s cycle later, with the polarity toggled). Control
/// signals are looked for in the gap after each packet, and call packets by their address.
/// </summary>
public sealed class PactorReceiver
{
    private const double AfcSeconds = 2;
    private const double AfcMinimumDb = 9;
    private const double AfcSearchHz = 150;

    /// <summary>Header bits weaker than this do not start a packet search.</summary>
    private const float HeaderMinimum = 0.2f;

    /// <summary>Mean soft magnitude below which a span is taken for noise.</summary>
    private const double QualityMinimum = 0.4;

    /// <summary>
    /// Seconds within which a second packet with the same CRC variant must follow for either to
    /// count. A 16-bit CRC tried in 16 variants, both polarities and both speeds at every sample
    /// passes on noise now and then (on air, about once in 50 minutes per channel), but such a
    /// packet comes alone; PACTOR always sends several (repeats and acknowledgements in ARQ,
    /// continuous packets in FEC).
    /// </summary>
    private const double ConfirmSeconds = 6;

    private static readonly int[] Bauds = [200, 100];

    private readonly double _rate;
    private readonly FskDemodulator _d100;
    private readonly FskDemodulator _d200;
    private readonly FskToneEstimator _estimator;
    private readonly float[] _s100;
    private readonly float[] _s200;

    /// <summary>Input power averaged over one 100 Bd bit, per sample: the soft decisions are normalised and look as sure on noise as on a signal.</summary>
    private readonly float[] _power;
    private readonly float[] _powerWindow;
    private double _powerSum;
    private double _noiseFloor = double.NaN;
    private readonly int _length;
    private readonly List<float> _tmp100 = [];
    private readonly List<float> _tmp200 = [];
    private readonly List<PactorEvent> _held = [];
    private PactorCrc? _heldCrc;
    private long _heldLast;
    private long _confirmedLast = long.MinValue;
    private PactorCrc? _confirmedCrc;
    private readonly float[] _soft = new float[PactorProtocol.PacketBits(200)];
    private readonly bool[] _bits = new bool[PactorProtocol.PacketBits(200)];
    private readonly List<(long Due, long After)> _csSearches = [];
    private long _n = -1;
    private long _samplesSinceAfc;
    private Pending? _pending;
    private long _lastEmittedStart = long.MinValue;

    public PactorReceiver(double sampleRate)
    {
        _rate = sampleRate;
        _d100 = new FskDemodulator(sampleRate, 100, PactorAir.ShiftHz);
        _d200 = new FskDemodulator(sampleRate, 200, PactorAir.ShiftHz);
        _estimator = new FskToneEstimator(sampleRate, 2.5);
        _length = (int)Math.Ceiling(sampleRate * ((2 * PactorProtocol.CycleSeconds) + PactorProtocol.PacketSeconds + 0.6));
        _s100 = new float[_length];
        _s200 = new float[_length];
        _power = new float[_length];
        _powerWindow = new float[Math.Max(1, (int)Math.Round(sampleRate / 100))];
    }

    /// <summary>The noise power the receiver measures between bursts, for gating control signals.</summary>
    public double NoiseFloor => _noiseFloor;

    public double SampleRate => _rate;

    /// <summary>Input samples so far.</summary>
    public long Samples => _n + 1;

    /// <summary>Where the AFC has put the centre between the tones, Hz from the channel centre.</summary>
    public double CentreHz => _d100.CentreHz;

    /// <summary>Last measured weaker-tone level over the noise, dB.</summary>
    public double? ToneDb { get; private set; }

    /// <summary>The CRC variant the packets heard so far use, once two packets close together have matched it.</summary>
    public PactorCrc? Crc { get; private set; }

    public void Process(ReadOnlySpan<float> iq, List<PactorEvent> events)
    {
        Afc(iq);
        _tmp100.Clear();
        _tmp200.Clear();
        _d100.Process(iq, _tmp100);
        _d200.Process(iq, _tmp200);
        for (var i = 0; i < _tmp100.Count; i++)
        {
            _n++;
            var at = (int)(_n % _length);
            _s100[at] = _tmp100[i];
            _s200[at] = _tmp200[i];
            var p = (iq[2 * i] * iq[2 * i]) + (iq[(2 * i) + 1] * iq[(2 * i) + 1]);
            var w = (int)(_n % _powerWindow.Length);
            _powerSum += p - _powerWindow[w];
            _powerWindow[w] = p;
            var mean = Math.Max(0, _powerSum / _powerWindow.Length);
            _power[at] = (float)mean;

            // Floor: falls fast to quiet stretches, creeps up slowly through bursts.
            _noiseFloor = double.IsNaN(_noiseFloor) ? mean : _noiseFloor + ((mean < _noiseFloor ? 0.01 : 0.00002) * (mean - _noiseFloor));
            Step(events);
        }
    }

    /// <summary>Reports what is pending and starts afresh (CRC lock and AFC are kept).</summary>
    public void Flush(List<PactorEvent> events)
    {
        if (_pending is { } p)
        {
            Emit(p.Event, p.End, events);
            _pending = null;
        }

        // Unconfirmed packets are dropped: a lone packet is taken for a chance CRC match.
        _held.Clear();
        _heldCrc = null;
        _confirmedLast = long.MinValue;
        _csSearches.Clear();
        Array.Clear(_s100);
        Array.Clear(_s200);
        Array.Clear(_power);
    }

    private void Afc(ReadOnlySpan<float> iq)
    {
        _estimator.Add(iq);
        _samplesSinceAfc += iq.Length / 2;
        if (_samplesSinceAfc < AfcSeconds * _rate)
        {
            return;
        }

        _samplesSinceAfc = 0;
        if (_estimator.Estimate([PactorAir.ShiftHz], AfcSearchHz) is { } tones)
        {
            ToneDb = tones.WeakerToneDb;
            if (tones.WeakerToneDb >= AfcMinimumDb && Math.Abs(tones.CentreHz - _d100.CentreHz) > 2)
            {
                _d100.Tune(tones.CentreHz, PactorAir.ShiftHz);
                _d200.Tune(tones.CentreHz, PactorAir.ShiftHz);
            }
        }

        _estimator.Reset();
    }

    private void Step(List<PactorEvent> events)
    {
        if (_pending is { } p && _n > p.Settle)
        {
            Emit(p.Event, p.End, events);
            _pending = null;
        }

        for (var i = _csSearches.Count - 1; i >= 0; i--)
        {
            if (_n >= _csSearches[i].Due)
            {
                if (FindControl(_csSearches[i].After) is { } cs)
                {
                    if (_held.Count > 0)
                    {
                        _held.Add(cs);
                    }
                    else
                    {
                        events.Add(cs);
                    }
                }

                _csSearches.RemoveAt(i);
            }
        }

        foreach (var baud in Bauds)
        {
            TryPacket(baud);
        }

        TryCall();
    }

    private void Emit(PactorEvent e, long end, List<PactorEvent> events)
    {
        if (Math.Abs(e.Start - _lastEmittedStart) < 0.3 * _rate)
        {
            return;
        }

        _lastEmittedStart = e.Start;
        if (e is PactorFrame f)
        {
            Confirm(f, events);
        }
        else
        {
            events.Add(e);
        }

        // The receiving station's CS falls in the 0.29 s gap after the packet.
        _csSearches.Add((end + (long)(0.31 * _rate), end));
    }

    /// <summary>
    /// Passes a packet on once a second one with the same CRC variant has come within
    /// <see cref="ConfirmSeconds"/>; until then holds it, with the control signals after it.
    /// </summary>
    private void Confirm(PactorFrame f, List<PactorEvent> events)
    {
        var window = (long)(ConfirmSeconds * _rate);
        if (_confirmedCrc == f.Crc && f.Start - _confirmedLast <= window)
        {
            events.Add(f);
            _confirmedLast = f.Start;
            return;
        }

        if (_held.Count > 0 && (_heldCrc != f.Crc || f.Start - _heldLast > window))
        {
            _held.Clear();
        }

        _held.Add(f);
        _heldCrc = f.Crc;
        _heldLast = f.Start;
        if (_held.Count(h => h is PactorFrame) < 2)
        {
            return;
        }

        events.AddRange(_held);
        _held.Clear();
        _heldCrc = null;
        _confirmedCrc = f.Crc;
        _confirmedLast = f.Start;
        Crc ??= f.Crc;
    }

    private void Offer(PactorEvent e, double quality, long end)
    {
        if (_pending is { } p && p.Quality >= quality)
        {
            return;
        }

        // Neighbouring sample offsets of the same packet pass too; the best one wins.
        _pending = new Pending(e, quality, end, _pending?.Settle ?? (end + (long)(_rate / 200)));
    }

    /// <summary>Soft value of bit <paramref name="k"/> of a span ending at sample <paramref name="end"/>.</summary>
    private float Soft(float[] buffer, double start, double sps, int k)
    {
        var at = (long)Math.Round(start + ((k + 1) * sps) - 1);
        return at < 0 || _n - at >= _length ? 0 : buffer[(int)(at % _length)];
    }

    private void TryPacket(int baud)
    {
        var sps = _rate / baud;
        var bits = PactorProtocol.PacketBits(baud);
        var start = _n + 1 - (bits * sps);
        if (start < 0)
        {
            return;
        }

        var buffer = baud == 100 ? _s100 : _s200;
        if (!HeaderAlternates(buffer, start, sps))
        {
            TryMemoryArq(baud, buffer, start, sps, bits);
            return;
        }

        double sum = 0;
        for (var k = 0; k < bits; k++)
        {
            _soft[k] = Soft(buffer, start, sps, k);
            sum += Math.Abs(_soft[k]);
        }

        var quality = sum / bits;
        if (quality < QualityMinimum)
        {
            return;
        }

        if (Decide(baud, bits, start, quality, 1) is null)
        {
            TryMemoryArq(baud, buffer, start, sps, bits);
        }
    }

    private bool HeaderAlternates(float[] buffer, double start, double sps)
    {
        var previous = Soft(buffer, start, sps, 0);
        if (Math.Abs(previous) < HeaderMinimum)
        {
            return false;
        }

        for (var k = 1; k < 8; k++)
        {
            var v = Soft(buffer, start, sps, k);
            if (Math.Abs(v) < HeaderMinimum || (v > 0) == (previous > 0))
            {
                return false;
            }

            previous = v;
        }

        return true;
    }

    /// <summary>Hard decisions on <see cref="_soft"/>, both polarities, every CRC variant still in play.</summary>
    private PactorFrame? Decide(int baud, int bits, double start, double quality, int copies)
    {
        for (var k = 0; k < bits; k++)
        {
            _bits[k] = _soft[k] > 0;
        }

        var bytes = PactorProtocol.ToBytes(_bits.AsSpan(0, bits));
        foreach (var inverted in new[] { false, true })
        {
            var frame = inverted ? [.. bytes.Select(b => (byte)~b)] : bytes;
            if (frame[0] is not (PactorProtocol.Header or unchecked((byte)~PactorProtocol.Header)))
            {
                continue;
            }

            var status = PactorStatus.FromByte(frame[^3]);
            if (!status.Plausible)
            {
                continue;
            }

            var body = frame.AsSpan(1);
            foreach (var crc in Crc is { } locked ? [locked] : PactorCrc.All)
            {
                if (crc.Check(body))
                {
                    var f = new PactorFrame((long)Math.Round(start), inverted, baud, frame[0], frame[1..^3], status, crc, copies, quality);
                    Offer(f, 10 + quality + copies, _n);
                    return f;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Memory ARQ: sums this span's soft decisions with the same span one or two cycles back
    /// (either sign, as the polarity toggles each cycle) and tries the CRC again. Only once a CRC
    /// variant is locked, so that the extra trials cannot raise false matches.
    /// </summary>
    private void TryMemoryArq(int baud, float[] buffer, double start, double sps, int bits)
    {
        if (Crc is null)
        {
            return;
        }

        var cycle = PactorProtocol.CycleSeconds * _rate;
        Span<float> current = stackalloc float[bits];
        Span<float> weighted = stackalloc float[bits];
        Span<float> earlierWeighted = stackalloc float[bits];
        double sum = 0;
        double power = 0;
        for (var k = 0; k < bits; k++)
        {
            current[k] = Soft(buffer, start, sps, k);
            var p = Soft(_power, start, sps, k);
            weighted[k] = current[k] * SignalShare(p);
            sum += Math.Abs(current[k]);
            power += p;
        }

        // A copy must really be there: 6 dB over the noise, or the earlier copy alone would pass
        // its CRC again a cycle later, summed with nothing.
        if (sum / bits < QualityMinimum * 0.75 || power / bits < 4 * _noiseFloor)
        {
            return;
        }

        for (var m = 1; m <= 2; m++)
        {
            for (var offset = -1; offset <= 1; offset++)
            {
                var earlier = start - (m * cycle) + offset;
                if (earlier < 0 || _n - earlier >= _length)
                {
                    continue;
                }

                // Each copy counts as far as it stands over the noise, so a faded stretch (whose
                // soft values are as large as a clean signal's, but random) does not outvote the
                // other copy. The earlier copy's header first; the rest only if a header passes.
                for (var k = 0; k < 8; k++)
                {
                    earlierWeighted[k] = Soft(buffer, earlier, sps, k) * SignalShare(earlier, sps, k);
                }

                var filled = 8;
                foreach (var sign in new[] { -1f, 1f })
                {
                    // The header of the summed copies must alternate before the rest is worth a look.
                    var previous = 0f;
                    var ok = true;
                    for (var k = 0; k < 8 && ok; k++)
                    {
                        var v = weighted[k] + (sign * earlierWeighted[k]);
                        ok = Math.Abs(v) >= HeaderMinimum && (k == 0 || (v > 0) != (previous > 0));
                        previous = v;
                    }

                    if (!ok)
                    {
                        continue;
                    }

                    for (; filled < bits; filled++)
                    {
                        earlierWeighted[filled] = Soft(buffer, earlier, sps, filled) * SignalShare(earlier, sps, filled);
                    }

                    double q = 0;
                    var agree = 0;
                    for (var k = 0; k < bits; k++)
                    {
                        _soft[k] = weighted[k] + (sign * earlierWeighted[k]);
                        q += Math.Abs(_soft[k]);
                        agree += (_soft[k] > 0) == (current[k] > 0) ? 1 : 0;
                    }

                    // The sum must mostly agree with this copy: it is this copy, mended, not the earlier one.
                    if (agree < 0.8 * bits)
                    {
                        continue;
                    }

                    if (Decide(baud, bits, start, q / bits / 2, 2) is not null)
                    {
                        return;
                    }
                }
            }
        }
    }

    /// <summary>
    /// The share of bit <paramref name="k"/>'s power that is signal rather than noise, 0 to 1:
    /// how much its soft value should count when copies are summed.
    /// </summary>
    private float SignalShare(double start, double sps, int k) => SignalShare(Soft(_power, start, sps, k));

    private float SignalShare(float power) => power > _noiseFloor ? (float)((power - _noiseFloor) / power) : 0f;

    private void TryCall()
    {
        var sps100 = _rate / 100;
        var sps200 = _rate / 200;
        var slowBits = 8 * (1 + PactorProtocol.AddressBytes);
        var fastBits = 8 * PactorProtocol.FastAddressBytes;
        var start = _n + 1 - (slowBits * sps100) - (fastBits * sps200);
        if (start < 0 || !HeaderAlternates(_s100, start, sps100))
        {
            return;
        }

        Span<bool> slow = stackalloc bool[slowBits];
        Span<bool> fast = stackalloc bool[fastBits];
        double quality = 0;
        for (var k = 0; k < slowBits; k++)
        {
            var v = Soft(_s100, start, sps100, k);
            quality += Math.Abs(v);
            slow[k] = v > 0;
        }

        quality /= slowBits;
        if (quality < QualityMinimum)
        {
            return;
        }

        var fastStart = start + (slowBits * sps100);
        for (var k = 0; k < fastBits; k++)
        {
            fast[k] = Soft(_s200, fastStart, sps200, k) > 0;
        }

        var slowBytes = PactorProtocol.ToBytes(slow);
        var fastBytes = PactorProtocol.ToBytes(fast);
        foreach (var inverted in new[] { false, true })
        {
            var address = slowBytes[1..].Select(b => inverted ? (byte)~b : b).ToArray();
            var copy = fastBytes.Select(b => inverted ? (byte)~b : b).ToArray();
            foreach (var reversed in new[] { false, true })
            {
                var a = reversed ? [.. address.Reverse()] : address;
                if (Callsign(a) is not { } call)
                {
                    continue;
                }

                var matches = copy.AsSpan().SequenceEqual(a.AsSpan(0, PactorProtocol.FastAddressBytes));
                if (call.Length == PactorProtocol.AddressBytes && !matches)
                {
                    continue;
                }

                Offer(new PactorCall((long)Math.Round(start), inverted, call, matches, reversed), quality + (matches ? 1 : 0), _n);
                return;
            }
        }
    }

    /// <summary>An address field read as a callsign: 3–8 callsign characters, then only 0F fill.</summary>
    internal static string? Callsign(ReadOnlySpan<byte> address)
    {
        var length = 0;
        while (length < address.Length && address[length] != PactorProtocol.AddressFill)
        {
            var c = (char)address[length];
            if (!(char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '/' or '-'))
            {
                return null;
            }

            length++;
        }

        for (var i = length; i < address.Length; i++)
        {
            if (address[i] != PactorProtocol.AddressFill)
            {
                return null;
            }
        }

        return length >= 3 ? Encoding.ASCII.GetString(address[..length]) : null;
    }

    /// <summary>
    /// The control signal ending between 0.1 and 0.31 s after sample <paramref name="after"/>:
    /// of the four patterns in either polarity, the one whose soft correlation peaks highest in
    /// that window, if it has at most one bit wrong there and clearly beats every other pattern
    /// (CS3 is CS4 shifted by two bits, so a part-overlapping alignment can match one too).
    /// </summary>
    private PactorControl? FindControl(long after)
    {
        var sps = _rate / 100;
        var best = new (double Score, int Errors, long Start)[8];
        Array.Fill(best, (double.MinValue, int.MaxValue, 0L));
        Span<float> soft = stackalloc float[PactorProtocol.ControlSignalBits];
        for (var end = after + (long)(0.1 * _rate); end <= after + (long)(0.31 * _rate) && end <= _n; end++)
        {
            var start = end + 1 - (PactorProtocol.ControlSignalBits * sps);
            if (start < 0 || _n - start >= _length)
            {
                continue;
            }

            // At least 6 dB over the noise through the whole signal.
            var quiet = false;
            for (var k = 0; k < soft.Length && !quiet; k++)
            {
                soft[k] = Soft(_s100, start, sps, k);
                quiet = Soft(_power, start, sps, k) < 4 * _noiseFloor;
            }

            if (quiet)
            {
                continue;
            }

            for (var i = 0; i < 4; i++)
            {
                double score = 0;
                var errors = 0;
                for (var k = 0; k < soft.Length; k++)
                {
                    var one = ((PactorProtocol.ControlSignals[i] >> k) & 1) != 0;
                    score += one ? soft[k] : -soft[k];
                    errors += (soft[k] > 0) == one ? 0 : 1;
                }

                score /= soft.Length;
                for (var inverted = 0; inverted < 2; inverted++)
                {
                    var j = (2 * i) + inverted;
                    var sc = inverted == 0 ? score : -score;
                    var er = inverted == 0 ? errors : soft.Length - errors;
                    if (sc > best[j].Score)
                    {
                        best[j] = (sc, er, (long)Math.Round(start));
                    }
                }
            }
        }

        var order = Enumerable.Range(0, 8).OrderByDescending(j => best[j].Score).ToArray();
        var top = best[order[0]];
        return top.Errors <= 1 && top.Score >= 0.5 && best[order[1]].Score < top.Score - 0.1
            ? new PactorControl(top.Start, (order[0] & 1) == 1, order[0] / 2, top.Errors)
            : null;
    }


    private sealed record Pending(PactorEvent Event, double Quality, long End, long Settle);
}
