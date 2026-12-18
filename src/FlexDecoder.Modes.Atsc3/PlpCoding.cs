using System.Collections.Concurrent;
using System.Numerics;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>The outer code of a PLP (A/322 §6.1.2, Table 9.19).</summary>
public enum PlpOuterCode
{
    Bch,
    Crc,
    None,
}

/// <summary>
/// The coding of one PLP as L1-Detail gives it (A/322 §6.1, Tables 6.1, 6.2, 6.14, 9.19, 9.20,
/// 9.22): FEC Frame length, outer code, code rate and constellation.
/// </summary>
public sealed record PlpCoding(int NInner, PlpOuterCode Outer, int Rate, int Modulation)
{
    /// <summary>From L1D_plp_fec_type, L1D_plp_mod and L1D_plp_cod; null when reserved or not allowed.</summary>
    public static PlpCoding? From(int fecType, int mod, int cod)
    {
        if (fecType is < 0 or > 5 || mod is < 0 or > 5 || cod is < 0 or > 11)
            return null;
        int n = fecType % 2 == 0 ? 16200 : 64800;
        if (n == 16200 && mod > 3)
            return null;
        var outer = (fecType / 2) switch { 0 => PlpOuterCode.Bch, 1 => PlpOuterCode.Crc, _ => PlpOuterCode.None };
        return new PlpCoding(n, outer, cod + 2, mod);
    }

    /// <summary>η_MOD: 2, 4, 6, 8, 10, 12.</summary>
    public int BitsPerCell => 2 * (Modulation + 1);

    /// <summary>Cells in one FEC Block.</summary>
    public int Cells => NInner / BitsPerCell;

    /// <summary>K_ldpc = N_outer.</summary>
    public int Kldpc => NInner / 15 * Rate;

    /// <summary>M_outer: 192 or 168 for BCH, 32 for CRC, 0 without.</summary>
    public int OuterParity => Outer switch
    {
        PlpOuterCode.Bch => NInner == 64800 ? 192 : 168,
        PlpOuterCode.Crc => 32,
        _ => 0,
    };

    /// <summary>K_payload: the Baseband Packet length, bits.</summary>
    public int PayloadBits => Kldpc - OuterParity;

    public int PayloadBytes => PayloadBits / 8;

    public string Describe() =>
        $"{L1Names.Modulation(Modulation)} {Rate}/15 {(NInner == 64800 ? "64K" : "16K")} LDPC"
        + Outer switch { PlpOuterCode.Bch => " + BCH", PlpOuterCode.Crc => " + CRC", _ => "" };
}

/// <summary>
/// The bit interleaver and demultiplexer of a PLP (A/322 §6.2, §6.3.3, Annex B): parity interleaver
/// (Type B codes), group-wise interleaver, Type A or B block interleaver, then bits taken in order
/// η_MOD at a time for each cell. Folded into one map from transmitted bit to codeword bit.
/// </summary>
public static class PlpBitInterleaver
{
    /// <summary>Tables 6.8 (64800) and 6.9 (16200): true for the Type B block interleaver, by [modulation][rate − 2].</summary>
    private static readonly string[] BlockTypeNormal = ["AAAAAAAAAAAA", "AAABAABBAAAA", "AAAAABABBAAB", "AAABBBBABBAB", "AAABABABBBAA", "AAAAABAAAAAA"];
    private static readonly string[] BlockTypeShort = ["AAAABBABAAAA", "AAAABBABABAB", "AAAABBABAAAA", "AAAABAAAABAA"];

    /// <summary>Table 6.10: rows in Part 1 and Part 2 of the Type A block interleaver, by modulation.</summary>
    private static readonly (int Nr1, int Nr2)[] TypeANormal = [(32400, 0), (16200, 0), (10800, 0), (7920, 180), (6480, 0), (5400, 0)];
    private static readonly (int Nr1, int Nr2)[] TypeAShort = [(7920, 180), (3960, 90), (2520, 180), (1800, 225)];

    /// <summary>
    /// Table 6.11: N_part1 of the Type B block interleaver, by modulation. (In the 2026 PDF the
    /// N_inner = 64800 columns sit one row high; read this way every Part 1 is whole sets of N_QCB_IG groups.)
    /// </summary>
    private static readonly int[] TypeBNormal = [64800, 64800, 64800, 63360, 64800, 64800];
    private static readonly int[] TypeBShort = [15840, 15840, 15120, 14400];

    private static readonly Lazy<Dictionary<(int, int, int), int[]>> GroupWise = new(() =>
        Atsc3Tables.Sections("groupwise.txt").ToDictionary(
            s => (int.Parse(s.Header[0]), int.Parse(s.Header[1]), int.Parse(s.Header[2])),
            s => Atsc3Tables.Integers(s.Data[0])));

    private static readonly ConcurrentDictionary<(int, int, int), int[]> Maps = new();

    /// <summary>True when the block interleaver is Type B.</summary>
    public static bool BlockTypeB(int nInner, int modulation, int rate) =>
        (nInner == 64800 ? BlockTypeNormal : BlockTypeShort)[modulation][rate - 2] == 'B';

    /// <summary>For each transmitted bit (cell s, bit i at s·η + i), the codeword bit λ it carries.</summary>
    public static int[] Map(PlpCoding coding) =>
        Maps.GetOrAdd((coding.NInner, coding.Modulation, coding.Rate), key => Build(key.Item1, key.Item2, key.Item3));

    private static int[] Build(int n, int modulation, int rate)
    {
        var code = LdpcCode.For(n, rate);
        int k = code.K, q = code.ParityInterleaverQ, eta = 2 * (modulation + 1);
        var pi = GroupWise.Value[(n, eta, rate)];

        // Parity interleaver, u → λ (§6.2.1): u_{K+360t+s} = λ_{K+Q·s+t}.
        int UToLambda(int u)
        {
            if (u < k || q == 0) return u;
            int t = (u - k) / 360, s = (u - k) % 360;
            return k + (q * s) + t;
        }

        // Group-wise interleaver (§6.2.2): Y_j = X_π(j).
        int VToLambda(int v) => UToLambda((pi[v / 360] * 360) + (v % 360));

        var map = new int[n];
        if (BlockTypeB(n, modulation, rate))
        {
            // §6.2.3.2: sets of η groups written row-wise (one group a row), read column-wise.
            int part1 = (n == 64800 ? TypeBNormal : TypeBShort)[modulation];
            int set = eta * 360;
            for (int j = 0; j < part1; j++)
            {
                int b = j / set, within = j % set;
                int column = within / eta, row = within % eta;
                map[j] = VToLambda((b * set) + (row * 360) + column);
            }
            for (int j = part1; j < n; j++)
                map[j] = VToLambda(j);
        }
        else
        {
            // §6.2.3.1: written column-wise (Part 1, then Part 2), read row-wise.
            var (nr1, nr2) = (n == 64800 ? TypeANormal : TypeAShort)[modulation];
            int part1 = eta * nr1;
            for (int j = 0; j < n; j++)
            {
                int v = j < part1
                    ? ((j % eta) * nr1) + (j / eta)
                    : part1 + (((j - part1) % eta) * nr2) + ((j - part1) / eta);
                map[j] = VToLambda(v);
            }
        }
        return map;
    }
}

/// <summary>
/// The PLP constellations (A/322 §6.3.4, Annex C): QPSK, the 2D non-uniform 16, 64 and 256QAM and
/// the 1D non-uniform 1024 and 4096QAM, each by code rate. All have unit mean power.
/// </summary>
public sealed class PlpConstellation
{
    private static readonly Lazy<Dictionary<(int, int), double[]>> Positions = new(() =>
        Atsc3Tables.Sections("nuc.txt").ToDictionary(
            s => (int.Parse(s.Header[0]), int.Parse(s.Header[1])),
            s => Atsc3Tables.Doubles(s.Data[0])));

    private static readonly ConcurrentDictionary<(int, int), PlpConstellation> Cache = new();

    private readonly Complex[] _points = [];       // 2D: indexed by the cell's bits read MSB first
    private readonly double[] _levels = [];        // 1D: amplitude by axis label
    private readonly int _axisBits;

    private PlpConstellation(int modulation, int rate)
    {
        Modulation = modulation;
        BitsPerCell = 2 * (modulation + 1);
        if (modulation == 0)
        {
            double a = 1 / Math.Sqrt(2);
            _points = [new(a, a), new(-a, a), new(a, -a), new(-a, -a)];
        }
        else if (modulation <= 3)
        {
            var w = Positions.Value[(1 << BitsPerCell, rate)];
            int b = w.Length / 2;
            _points = new Complex[4 * b];
            for (int i = 0; i < b; i++)
            {
                var p = new Complex(w[2 * i], w[(2 * i) + 1]);
                _points[i] = p;
                _points[b + i] = -Complex.Conjugate(p);
                _points[(2 * b) + i] = Complex.Conjugate(p);
                _points[(3 * b) + i] = -p;
            }
        }
        else
        {
            // Tables C.3.1–C.3.4: per axis, the first bit is the sign (1 negative) and the rest a
            // reflected Gray code counting down from u_{v−1}.
            var u = Positions.Value[(1 << BitsPerCell, rate)];
            _axisBits = BitsPerCell / 2;
            int half = 1 << (_axisBits - 1);
            _levels = new double[1 << _axisBits];
            for (int label = 0; label < _levels.Length; label++)
            {
                int rest = label & (half - 1), binary = rest;
                for (int shift = 1; shift < _axisBits; shift <<= 1)
                    binary ^= binary >> shift;
                double magnitude = u[half - 1 - binary];
                _levels[label] = (label & half) != 0 ? -magnitude : magnitude;
            }
        }
    }

    public static PlpConstellation For(int modulation, int rate) =>
        Cache.GetOrAdd((modulation, rate), key => new PlpConstellation(key.Item1, key.Item2));

    public int Modulation { get; }

    public int BitsPerCell { get; }

    /// <summary>The point for the cell bits y_0 … y_{η−1} (y_0 first).</summary>
    public Complex Point(ReadOnlySpan<byte> bits)
    {
        if (_levels.Length == 0)
        {
            int label = 0;
            foreach (byte b in bits) label = (label << 1) | b;
            return _points[label];
        }
        int re = 0, im = 0;
        for (int i = 0; i < bits.Length; i += 2)
        {
            im = (im << 1) | bits[i];
            re = (re << 1) | bits[i + 1];
        }
        return new Complex(_levels[re], _levels[im]);
    }

    /// <summary>All points, indexed by the cell's bits read MSB first (y_0 the MSB).</summary>
    public Complex[] Points()
    {
        int count = 1 << BitsPerCell;
        var all = new Complex[count];
        var bits = new byte[BitsPerCell];
        for (int label = 0; label < count; label++)
        {
            for (int i = 0; i < BitsPerCell; i++)
                bits[i] = (byte)((label >> (BitsPerCell - 1 - i)) & 1);
            all[label] = Point(bits);
        }
        return all;
    }

    /// <summary>Max-log LLRs (positive for 0), η per cell in cell order; <paramref name="weights"/> is |H|²/σ² per cell.</summary>
    public void Demap(ReadOnlySpan<Complex> cells, ReadOnlySpan<float> weights, Span<float> llr)
    {
        int eta = BitsPerCell;
        if (_levels.Length == 0)
        {
            var distance = new double[_points.Length];
            for (int s = 0; s < cells.Length; s++)
            {
                var c = cells[s];
                for (int p = 0; p < _points.Length; p++)
                {
                    double dr = c.Real - _points[p].Real, di = c.Imaginary - _points[p].Imaginary;
                    distance[p] = (dr * dr) + (di * di);
                }
                for (int k = 0; k < eta; k++)
                {
                    double zero = double.MaxValue, one = double.MaxValue;
                    int bit = eta - 1 - k;
                    for (int p = 0; p < distance.Length; p++)
                    {
                        if (((p >> bit) & 1) == 0) { if (distance[p] < zero) zero = distance[p]; }
                        else if (distance[p] < one) one = distance[p];
                    }
                    llr[(s * eta) + k] = (float)(weights[s] * (one - zero));
                }
            }
            return;
        }

        var d = new double[_levels.Length];
        for (int s = 0; s < cells.Length; s++)
        {
            for (int axis = 0; axis < 2; axis++)
            {
                double value = axis == 0 ? cells[s].Imaginary : cells[s].Real;
                for (int p = 0; p < d.Length; p++)
                    d[p] = (value - _levels[p]) * (value - _levels[p]);
                for (int k = 0; k < _axisBits; k++)
                {
                    double zero = double.MaxValue, one = double.MaxValue;
                    int bit = _axisBits - 1 - k;
                    for (int p = 0; p < d.Length; p++)
                    {
                        if (((p >> bit) & 1) == 0) { if (d[p] < zero) zero = d[p]; }
                        else if (d[p] < one) one = d[p];
                    }
                    // Imaginary part from y_0, y_2, …; real part from y_1, y_3, ….
                    llr[(s * eta) + (2 * k) + axis] = (float)(weights[s] * (one - zero));
                }
            }
        }
    }
}

/// <summary>What one PLP FEC Block gave.</summary>
public sealed record PlpBlockResult(byte[]? Packet, bool LdpcConverged, int LdpcIterations, int BchCorrected, bool OuterOk);

/// <summary>
/// One PLP FEC Block (A/322 §5.2.3, §6): a Baseband Packet scrambled, outer coded, LDPC coded, bit
/// interleaved and mapped to cells; and back.
/// </summary>
public sealed class PlpBlockCodec
{
    private static readonly ConcurrentDictionary<PlpCoding, PlpBlockCodec> Cache = new();

    private readonly int[] _map;
    private readonly PlpConstellation _constellation;
    private readonly LdpcCode _code;

    private PlpBlockCodec(PlpCoding coding)
    {
        Coding = coding;
        _map = PlpBitInterleaver.Map(coding);
        _constellation = PlpConstellation.For(coding.Modulation, coding.Rate);
        _code = LdpcCode.For(coding.NInner, coding.Rate);
    }

    public static PlpBlockCodec For(PlpCoding coding) => Cache.GetOrAdd(coding, c => new PlpBlockCodec(c));

    public PlpCoding Coding { get; }

    public int Cells => Coding.Cells;

    /// <summary>Encodes one Baseband Packet of <see cref="PlpCoding.PayloadBytes"/> bytes (header included, not yet scrambled).</summary>
    public Complex[] Encode(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != Coding.PayloadBytes)
            throw new ArgumentException($"A Baseband Packet here is {Coding.PayloadBytes} bytes.", nameof(packet));
        var bits = L1Scrambler.Apply(ToBits(packet));
        byte[] outer = Coding.Outer switch
        {
            PlpOuterCode.Bch => BchCode.For(Coding.NInner).Encode(bits),
            PlpOuterCode.Crc => WithCrc(bits),
            _ => bits,
        };
        var codeword = _code.Encode(outer);
        int eta = Coding.BitsPerCell;
        var cells = new Complex[Cells];
        var cellBits = new byte[eta];
        for (int s = 0; s < cells.Length; s++)
        {
            for (int i = 0; i < eta; i++)
                cellBits[i] = codeword[_map[(s * eta) + i]];
            cells[s] = _constellation.Point(cellBits);
        }
        return cells;
    }

    /// <summary>
    /// Decodes equalised cells with per-cell reliabilities (|H|²/σ²). The packet is null when the
    /// outer code rejects the block, or, with no outer code, when LDPC did not converge.
    /// </summary>
    public PlpBlockResult Decode(ReadOnlySpan<Complex> cells, ReadOnlySpan<float> weights, int maxIterations = 50)
    {
        int eta = Coding.BitsPerCell;
        var llr = new float[Cells * eta];
        _constellation.Demap(cells[..Cells], weights[..Cells], llr);
        var cw = new float[Coding.NInner];
        for (int j = 0; j < llr.Length; j++)
            cw[_map[j]] = llr[j];
        var (bits, converged, iterations) = _code.Decode(cw, maxIterations);
        var outer = bits.AsSpan(0, Coding.Kldpc).ToArray();
        int corrected = 0;
        bool ok;
        switch (Coding.Outer)
        {
            case PlpOuterCode.Bch:
                corrected = BchCode.For(Coding.NInner).Correct(outer);
                ok = corrected >= 0;
                break;
            case PlpOuterCode.Crc:
                ok = L1Crc.Check(outer, outer.Length);
                break;
            default:
                ok = converged;
                break;
        }
        if (!ok)
            return new PlpBlockResult(null, converged, iterations, corrected, false);
        var payload = L1Scrambler.Apply(outer.AsSpan(0, Coding.PayloadBits).ToArray());
        return new PlpBlockResult(FromBits(payload), converged, iterations, corrected, true);
    }

    private static byte[] WithCrc(byte[] bits)
    {
        var withCrc = new byte[bits.Length + 32];
        bits.CopyTo(withCrc, 0);
        L1Crc.Append(withCrc);
        return withCrc;
    }

    internal static byte[] ToBits(ReadOnlySpan<byte> bytes)
    {
        var bits = new byte[bytes.Length * 8];
        for (int i = 0; i < bits.Length; i++)
            bits[i] = (byte)((bytes[i / 8] >> (7 - (i % 8))) & 1);
        return bits;
    }

    internal static byte[] FromBits(ReadOnlySpan<byte> bits)
    {
        var bytes = new byte[bits.Length / 8];
        for (int i = 0; i < bytes.Length * 8; i++)
            bytes[i / 8] |= (byte)(bits[i] << (7 - (i % 8)));
        return bytes;
    }
}
