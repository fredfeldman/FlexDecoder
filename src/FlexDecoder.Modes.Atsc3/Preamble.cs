using System.Collections.Concurrent;
using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// Where the cells of one preamble symbol go (A/322 §7.2.3, §7.2.6.2, §8.1): its carriers, the
/// preamble pilots (every D_X-th relative carrier), the common continual pilots (Annex D, absolute
/// indices) and the data cells in carrier order. Tone reservation is not modelled.
/// </summary>
public sealed class PreambleSymbolLayout
{
    /// <summary>A/322 Table 8.5: common continual pilots at 8.52 dB.</summary>
    public static readonly double ContinualPilotAmplitude = Math.Pow(10, 8.52 / 20);

    /// <summary>A/322 Table D.1.1, CP32, absolute carrier indices.</summary>
    internal static readonly int[] Cp32 =
    [
        236, 316, 356, 412, 668, 716, 868, 1100, 1228, 1268, 1340, 1396, 1876, 1916, 2140, 2236, 2548, 2644, 2716, 2860,
        3004, 3164, 3236, 3436, 3460, 3700, 3836, 4028, 4124, 4132, 4156, 4316, 4636, 5012, 5132, 5140, 5332, 5372, 5500,
        5524, 5788, 6004, 6020, 6092, 6428, 6452, 6500, 6740, 7244, 7316, 7372, 7444, 7772, 7844, 7924, 8020, 8164, 8308,
        8332, 8348, 8788, 8804, 9116, 9140, 9292, 9412, 9436, 9604, 10076, 10204, 10340, 10348, 10420, 10660, 10684,
        10708, 11068, 11132, 11228, 11356, 11852, 11860, 11884, 12044, 12116, 12164, 12268, 12316, 12700, 12772,
        12820, 12988, 13300, 13340, 13564, 13780, 13868, 14084, 14308, 14348, 14660, 14828, 14876, 14948, 15332,
        15380, 15484, 15532, 15604, 15764, 15788, 15796, 16292, 16420, 16516, 16580, 16940, 16964, 16988, 17228,
        17300, 17308, 17444, 17572, 18044, 18212, 18236, 18356, 18508, 18532, 18844, 18860, 19300, 19316, 19340,
        19484, 19628, 19724, 19804, 19876, 20204, 20276, 20332, 20404, 20908, 21148, 21196, 21220, 21556, 21628,
        21644, 21860, 22124, 22148, 22276, 22316, 22508, 22516, 22636, 23012, 23332, 23492, 23516, 23524, 23620,
        23812, 23948, 24188, 24212, 24412, 24484, 24644, 24788, 24932, 25004, 25100, 25412, 25508, 25732, 25772,
        26252, 26308, 26380, 26420, 26548, 26780, 26932, 26980, 27236, 27292, 27332, 27412,
    ];

    /// <summary>A/322 Table 8.6: preamble pilot boost, dB, by (FFT size, guard interval samples, D_X).</summary>
    private static readonly Dictionary<(int, int, int), double> PilotBoostDb = new()
    {
        [(8192, 192, 16)] = 5.30, [(8192, 384, 8)] = 3.60, [(8192, 512, 6)] = 2.90, [(8192, 768, 4)] = 1.80,
        [(8192, 1024, 3)] = 0.90, [(8192, 1536, 4)] = 1.80, [(8192, 2048, 3)] = 0.90,
        [(16384, 192, 32)] = 6.80, [(16384, 384, 16)] = 5.30, [(16384, 512, 12)] = 4.60, [(16384, 768, 8)] = 3.60,
        [(16384, 1024, 6)] = 2.90, [(16384, 1536, 4)] = 2.10, [(16384, 2048, 3)] = 1.30, [(16384, 2432, 3)] = 1.30,
        [(16384, 3072, 4)] = 2.10, [(16384, 3648, 4)] = 2.10, [(16384, 4096, 3)] = 1.30,
        [(32768, 192, 32)] = 6.80, [(32768, 384, 32)] = 6.80, [(32768, 512, 24)] = 6.20, [(32768, 768, 16)] = 5.30,
        [(32768, 1024, 12)] = 4.60, [(32768, 1536, 8)] = 4.00, [(32768, 2048, 6)] = 3.20, [(32768, 2432, 6)] = 3.20,
        [(32768, 3072, 8)] = 4.00, [(32768, 3072, 3)] = 1.30, [(32768, 3648, 8)] = 4.00, [(32768, 3648, 3)] = 1.30,
        [(32768, 4096, 3)] = 1.30, [(32768, 4864, 3)] = 1.30,
    };

    private static readonly ConcurrentDictionary<(int, int, int, int), PreambleSymbolLayout> Cache = new();

    private PreambleSymbolLayout(int fftSize, int guardInterval, int dx, int reduction)
    {
        FftSize = fftSize;
        GuardInterval = guardInterval;
        Dx = dx;
        Reduction = reduction;
        int unit = fftSize / 8192 * 96;
        int maxCarriers = (fftSize / 8192 * 6912) + 1;
        Carriers = maxCarriers - (reduction * unit);
        AbsoluteOffset = reduction * unit / 2;
        PilotAmplitude = Math.Pow(10, PilotBoostDb.GetValueOrDefault((fftSize, guardInterval, dx), 0) / 20);

        int step = 32768 / fftSize;
        var cp = new SortedSet<int>();
        for (int i = 0; i < Cp32.Length / step; i++)
        {
            // CP16(k') = ⌈CP32(2k')/2⌉, CP8(k'') = ⌈CP32(4k'')/4⌉ (A/322 §8.1.4.1).
            int k = ((Cp32[i * step] + step - 1) / step) - AbsoluteOffset;
            if (k >= 0 && k < Carriers && k % dx != 0)
                cp.Add(k);
        }
        ContinualPilots = [.. cp];
        var pilot = Enumerable.Range(0, Carriers).Where(k => k % dx == 0).ToArray();
        Pilots = pilot;
        var data = new List<int>(Carriers);
        for (int k = 0; k < Carriers; k++)
            if (k % dx != 0 && !cp.Contains(k))
                data.Add(k);
        DataCarriers = [.. data];
    }

    public static PreambleSymbolLayout For(int fftSize, int guardInterval, int dx, int reduction)
    {
        if (fftSize is not (8192 or 16384 or 32768) || reduction is < 0 or > 4 || dx < 1)
            throw new ArgumentOutOfRangeException(nameof(fftSize));
        return Cache.GetOrAdd((fftSize, guardInterval, dx, reduction), k => new PreambleSymbolLayout(k.Item1, k.Item2, k.Item3, k.Item4));
    }

    public int FftSize { get; }
    public int GuardInterval { get; }
    public int Dx { get; }

    /// <summary>C_red_coeff, 0–4.</summary>
    public int Reduction { get; }

    /// <summary>NoC.</summary>
    public int Carriers { get; }

    /// <summary>Absolute index of relative carrier 0.</summary>
    public int AbsoluteOffset { get; }

    /// <summary>A_Preamble.</summary>
    public double PilotAmplitude { get; }

    public int[] Pilots { get; }

    /// <summary>Common continual pilots not on a preamble pilot carrier.</summary>
    public int[] ContinualPilots { get; }

    public int[] DataCarriers { get; }

    public int DataCells => DataCarriers.Length;

    /// <summary>FFT bin of relative carrier k: the spectrum is centred on carrier (NoC − 1)/2.</summary>
    public int Bin(int k) => (k - ((Carriers - 1) / 2) + FftSize) % FftSize;

    /// <summary>The pilot values of this symbol, by relative carrier.</summary>
    public (int Carrier, double Value)[] PilotValues()
    {
        var r = ReferenceSequence(Carriers);
        var list = Pilots.Select(k => (k, 2 * PilotAmplitude * (0.5 - r[k])))
            .Concat(ContinualPilots.Select(k => (k, 2 * ContinualPilotAmplitude * (0.5 - r[k]))));
        return [.. list.OrderBy(p => p.Item1)];
    }

    /// <summary>
    /// The reference sequence r_k (A/322 §8.1.2, Figure 8.2): G(x) = 1+X^9+X^10+X^12+X^13, loaded
    /// with 0000 0000 1101 1 at every symbol, output from x13.
    /// </summary>
    public static byte[] ReferenceSequence(int count)
    {
        var x = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 1, 1 };
        var r = new byte[count];
        for (int n = 0; n < count; n++)
        {
            r[n] = x[12];
            byte feedback = (byte)(x[8] ^ x[9] ^ x[11] ^ x[12]);
            Array.Copy(x, 0, x, 1, 12);
            x[0] = feedback;
        }
        return r;
    }
}

/// <summary>The frequency interleaver (A/322 §7.3), reset at the first preamble symbol.</summary>
public static class FrequencyInterleaver
{
    // The address sequence before the symbol offset, by FFT size and symbol parity, and the
    // offsets G_m in turn by FFT size: a symbol's addresses are built from these.
    private static readonly ConcurrentDictionary<(int, int), int[]> Raw = new();
    private static readonly ConcurrentDictionary<int, List<int>> Offsets = new();
    private static readonly ConcurrentDictionary<(int, int, int), int[]> Recent = new();

    private static readonly int[] Perm8Even = [5, 11, 3, 0, 10, 8, 6, 9, 2, 4, 1, 7];
    private static readonly int[] Perm8Odd = [8, 10, 7, 6, 0, 5, 2, 1, 3, 9, 4, 11];
    private static readonly int[] Perm16Even = [8, 4, 3, 2, 0, 11, 1, 5, 12, 10, 6, 7, 9];
    private static readonly int[] Perm16Odd = [7, 9, 5, 3, 11, 1, 4, 0, 2, 12, 10, 8, 6];
    private static readonly int[] Perm32 = [6, 5, 0, 10, 8, 1, 11, 12, 2, 9, 4, 3, 13, 7];

    /// <summary>H_l(p) for p = 0 … <paramref name="cells"/> − 1, symbol <paramref name="symbol"/> after the reset.</summary>
    public static int[] Addresses(int fftSize, int symbol, int cells)
    {
        if (Recent.TryGetValue((fftSize, symbol, cells), out var cached))
            return cached;
        int parity = fftSize == 32768 ? 0 : symbol % 2;
        var raw = Raw.GetOrAdd((fftSize, parity), key => BuildRaw(key.Item1, key.Item2));
        int g = Offset(fftSize, symbol / 2);
        var h = new int[cells];
        int p = 0;
        for (int i = 0; i < raw.Length && p < cells; i++)
        {
            int address = raw[i] ^ g;
            if (address < cells)
                h[p++] = address;
        }
        if (p != cells)
            throw new InvalidOperationException("Frequency interleaver produced too few addresses.");
        if (Recent.Count > 256)
            Recent.Clear();
        Recent[(fftSize, symbol, cells)] = h;
        return h;
    }

    /// <summary>Symbol offset G_m.</summary>
    private static int Offset(int fftSize, int m)
    {
        var list = Offsets.GetOrAdd(fftSize, n => [(1 << (int)Math.Log2(n)) - 1]);
        lock (list)
        {
            int nr = (int)Math.Log2(fftSize);
            while (list.Count <= m)
            {
                int g = list[^1];
                int b(int j) => (g >> j) & 1;
                int top = fftSize switch
                {
                    8192 => b(0) ^ b(1) ^ b(4) ^ b(5) ^ b(9) ^ b(11),
                    16384 => b(0) ^ b(1) ^ b(2) ^ b(12),
                    _ => b(0) ^ b(1),
                };
                list.Add((g >> 1) | (top << (nr - 1)));
            }
            return list[m];
        }
    }

    private static int[] BuildRaw(int fftSize, int parity)
    {
        int nr = (int)Math.Log2(fftSize);
        int bits = nr - 1;
        int[] perm = fftSize switch
        {
            8192 => parity == 0 ? Perm8Even : Perm8Odd,
            16384 => parity == 0 ? Perm16Even : Perm16Odd,
            _ => Perm32,
        };

        var raw = new int[fftSize];
        int rp = 0;
        for (int i = 0; i < fftSize; i++)
        {
            if (i == 2)
                rp = 1;
            else if (i > 2)
            {
                int b(int j) => (rp >> j) & 1;
                int top = fftSize switch
                {
                    8192 => b(0) ^ b(1) ^ b(4) ^ b(6),
                    16384 => b(0) ^ b(1) ^ b(4) ^ b(5) ^ b(9) ^ b(11),
                    _ => b(0) ^ b(1) ^ b(2) ^ b(12),
                };
                rp = (rp >> 1) | (top << (bits - 1));
            }

            int r = 0;
            for (int col = 0; col < bits; col++)
                r |= ((rp >> (bits - 1 - col)) & 1) << perm[col];
            raw[i] = ((i % 2) << (nr - 1)) | r;
        }
        return raw;
    }

    /// <summary>Interleaved cells a from framing output x.</summary>
    public static T[] Interleave<T>(IReadOnlyList<T> x, int fftSize, int symbol)
    {
        var h = Addresses(fftSize, symbol, x.Count);
        var a = new T[x.Count];
        bool scatter = fftSize == 32768 && symbol % 2 == 0;
        for (int p = 0; p < a.Length; p++)
        {
            if (scatter) a[h[p]] = x[p];
            else a[p] = x[h[p]];
        }
        return a;
    }

    public static T[] Deinterleave<T>(IReadOnlyList<T> a, int fftSize, int symbol)
    {
        var h = Addresses(fftSize, symbol, a.Count);
        var x = new T[a.Count];
        bool scatter = fftSize == 32768 && symbol % 2 == 0;
        for (int p = 0; p < x.Length; p++)
        {
            if (scatter) x[p] = a[h[p]];
            else x[h[p]] = a[p];
        }
        return x;
    }
}

/// <summary>Where L1 signalling sits in the preamble (A/322 §7.2.5.2).</summary>
public static class PreambleMapping
{
    /// <summary>The symbol layouts: the first at C_red 4, the rest at L1B_preamble_reduced_carriers.</summary>
    public static PreambleSymbolLayout[] Layouts(PreambleParameters p, int symbols, int reduction) =>
        Enumerable.Range(0, symbols)
            .Select(l => PreambleSymbolLayout.For(p.FftSize, p.GuardIntervalSamples, p.PilotDx, l == 0 ? 4 : reduction))
            .ToArray();

    /// <summary>The L1-Detail block interleaver: L_c = N_P columns written row-wise, read column-wise.</summary>
    public static T[] InterleaveDetail<T>(IReadOnlyList<T> x, int symbols)
    {
        int rows = x.Count / symbols;
        var y = x.ToArray();
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < symbols; i++)
                y[(i * rows) + j] = x[(j * symbols) + i];
        return y;
    }

    public static T[] DeinterleaveDetail<T>(IReadOnlyList<T> y, int symbols)
    {
        int rows = y.Count / symbols;
        var x = y.ToArray();
        for (int j = 0; j < rows; j++)
            for (int i = 0; i < symbols; i++)
                x[(j * symbols) + i] = y[(i * rows) + j];
        return x;
    }
}

/// <summary>
/// The test-signal side of stage 2: an ATSC 3.0 frame start (bootstrap, then a preamble carrying
/// L1-Basic and L1-Detail, then a little OFDM filler for the subframe) at the post-bootstrap rate.
/// </summary>
public static class PreambleModulator
{
    /// <summary>
    /// Encodes the L1 signalling and fills in the L1-Basic fields that follow from it (sizes, cell
    /// counts, number of preamble symbols). L1-Detail additional parity is not sent. The cells left
    /// in the last symbol carry <paramref name="payload"/> (PLP data of the first subframe) when it
    /// is given, random QPSK standing in for it otherwise.
    /// </summary>
    public static Complex[][] Cells(PreambleParameters p, L1Basic basic, L1Detail detail, Random random, IReadOnlyList<Complex>? payload = null)
    {
        int detailMode = basic.DetailMode ?? throw new ArgumentException("Reserved L1-Detail FEC type.");
        basic.L1DetailAdditionalParityMode = 0;
        var detailBits = detail.ToBits(basic);
        var detailCells = L1Fec.EncodeDetail(detailBits, detailMode);
        basic.L1DetailTotalCells = detailCells.Length;

        var basicFec = L1Fec.For(false, p.L1BasicMode);
        var first = PreambleSymbolLayout.For(p.FftSize, p.GuardIntervalSamples, p.PilotDx, 4);
        var other = PreambleSymbolLayout.For(p.FftSize, p.GuardIntervalSamples, p.PilotDx, basic.PreambleReducedCarriers);
        int spare = first.DataCells - basicFec.Cells;
        int symbols = 1 + Math.Max(0, (detailCells.Length - spare + other.DataCells - 1) / other.DataCells);
        if (spare < 0 || symbols > 8)
            throw new ArgumentException("The L1 signalling does not fit in 8 preamble symbols.");
        basic.PreambleNumSymbols = symbols - 1;

        var basicCells = basicFec.Encode(basic.ToBits());
        var queue = new Queue<Complex>(PreambleMapping.InterleaveDetail(detailCells, symbols));
        var qpsk = L1Mapper.Constellation(1);
        var layouts = PreambleMapping.Layouts(p, symbols, basic.PreambleReducedCarriers);
        var result = new Complex[symbols][];
        for (int l = 0; l < symbols; l++)
        {
            var x = new Complex[layouts[l].DataCells];
            int n = 0;
            if (l == 0)
                foreach (var c in basicCells) x[n++] = c;
            while (n < x.Length && queue.Count > 0) x[n++] = queue.Dequeue();
            if (payload is not null && l == symbols - 1)
            {
                if (payload.Count != x.Length - n)
                    throw new ArgumentException($"The last preamble symbol has room for {x.Length - n} PLP cells.", nameof(payload));
                foreach (var c in payload) x[n++] = c;
            }
            while (n < x.Length) x[n++] = qpsk[random.Next(4)]; // PLP data stands in for the rest
            result[l] = x;
        }
        return result;
    }

    /// <summary>One OFDM symbol, guard interval first, at unit mean power.</summary>
    public static Complex[] Symbol(PreambleSymbolLayout layout, int symbolIndex, IReadOnlyList<Complex> dataCells)
    {
        var spectrum = new Complex[layout.FftSize];
        var a = FrequencyInterleaver.Interleave(dataCells, layout.FftSize, symbolIndex);
        for (int i = 0; i < a.Length; i++)
            spectrum[layout.Bin(layout.DataCarriers[i])] = a[i];
        foreach (var (k, v) in layout.PilotValues())
            spectrum[layout.Bin(k)] = v;
        double power = spectrum.Sum(c => c.Magnitude * c.Magnitude);
        var time = Ofdm.Inverse(spectrum);
        double scale = layout.FftSize / Math.Sqrt(power);
        var output = new Complex[layout.GuardInterval + layout.FftSize];
        for (int t = 0; t < output.Length; t++)
            output[t] = time[(t - layout.GuardInterval + layout.FftSize) % layout.FftSize] * scale;
        return output;
    }

    /// <summary>
    /// Bootstrap and preamble at the post-bootstrap rate, then <paramref name="fillerSymbols"/>
    /// symbols of random QPSK standing in for the first subframe. Returns complex samples and the
    /// index where the preamble starts.
    /// </summary>
    public static (Complex[] Samples, int PreambleStart) Frame(BootstrapInfo info, L1Basic basic, L1Detail detail, int seed, int fillerSymbols = 2)
    {
        var p = info.Preamble ?? throw new ArgumentException("Not an ATSC 3.0 preamble structure.");
        double rate = info.PostBootstrapSampleRateHz ?? throw new ArgumentException("Reserved bsr_coefficient.");
        var random = new Random(seed);
        var cells = Cells(p, basic, detail, random);
        var layouts = PreambleMapping.Layouts(p, cells.Length, basic.PreambleReducedCarriers);

        var bootstrap = ResampleBootstrap(BootstrapModulator.Generate(info), rate);
        var samples = new List<Complex>(bootstrap);
        int start = samples.Count;
        for (int l = 0; l < cells.Length; l++)
            samples.AddRange(Symbol(layouts[l], l, cells[l]));
        var qpsk = L1Mapper.Constellation(1);
        var tail = layouts[^1];
        for (int f = 0; f < fillerSymbols; f++)
        {
            var spectrum = new Complex[tail.FftSize];
            for (int k = 0; k < tail.Carriers; k++)
                spectrum[tail.Bin(k)] = qpsk[random.Next(4)];
            var time = Ofdm.Inverse(spectrum);
            double scale = tail.FftSize / Math.Sqrt(tail.Carriers);
            for (int t = -tail.GuardInterval; t < tail.FftSize; t++)
                samples.Add(time[(t + tail.FftSize) % tail.FftSize] * scale);
        }
        return ([.. samples], start);
    }

    /// <summary>The bootstrap at the post-bootstrap rate, its start at sample 0.</summary>
    public static Complex[] BootstrapSamples(BootstrapInfo info) =>
        ResampleBootstrap(BootstrapModulator.Generate(info), info.PostBootstrapSampleRateHz ?? throw new ArgumentException("Reserved bsr_coefficient."));

    /// <summary>The bootstrap (6.144 MS/s) at <paramref name="rate"/>, its start kept at sample 0.</summary>
    private static Complex[] ResampleBootstrap(float[] iq, double rate)
    {
        int length = (int)Math.Round(iq.Length / 2 * rate / Bootstrap.SampleRate);
        if (Math.Abs(rate - Bootstrap.SampleRate) < 1)
            return Enumerable.Range(0, length).Select(i => new Complex(iq[2 * i], iq[(2 * i) + 1])).ToArray();
        int up = (int)Math.Round(rate / 384_000), down = 16;
        var resampler = new RationalResampler(up, down, Bootstrap.SampleRate, 2_300_000);
        int delay = (int)Math.Round(resampler.GroupDelayOutputSamples);
        var padded = new float[iq.Length + (4 * (delay + 64))];
        iq.CopyTo(padded, 0);
        var output = resampler.Process(padded);
        var result = new Complex[length];
        for (int i = 0; i < length; i++)
            result[i] = new Complex(output[2 * (i + delay)], output[(2 * (i + delay)) + 1]);
        return result;
    }
}

/// <summary>FFTs of Complex arrays through the shared radix-2 transform.</summary>
internal static class Ofdm
{
    private static readonly ConcurrentDictionary<int, Fft> Transforms = new();

    public static Complex[] Forward(ReadOnlySpan<Complex> x)
    {
        var buffer = new float[2 * x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            buffer[2 * i] = (float)x[i].Real;
            buffer[(2 * i) + 1] = (float)x[i].Imaginary;
        }
        Transforms.GetOrAdd(x.Length, n => new Fft(n)).Forward(buffer);
        var y = new Complex[x.Length];
        for (int i = 0; i < y.Length; i++)
            y[i] = new Complex(buffer[2 * i], buffer[(2 * i) + 1]);
        return y;
    }

    /// <summary>Inverse transform, scaled by 1/N.</summary>
    public static Complex[] Inverse(Complex[] x)
    {
        var conj = x.Select(Complex.Conjugate).ToArray();
        var y = Forward(conj);
        for (int i = 0; i < y.Length; i++)
            y[i] = Complex.Conjugate(y[i]) / x.Length;
        return y;
    }
}

/// <summary>What one preamble gave: L1-Basic, and L1-Detail when it could be read.</summary>
public sealed record PreambleDecode(
    L1Basic Basic,
    L1Detail? Detail,
    int Symbols,
    double SnrDb,
    string? DetailProblem,
    L1DecodeResult BasicFec)
{
    /// <summary>The preamble's data cells after the L1 signalling, in order: PLP data of the first subframe sits at their end.</summary>
    public SoftCell[] Payload { get; init; } = [];
}

/// <summary>
/// Demodulates preamble symbols and decodes the L1 signalling in them. Takes complex samples at
/// the post-bootstrap rate with the carrier offset already removed, starting at the first
/// preamble symbol's guard interval (timing within a quarter of the guard interval is enough:
/// the residual delay is measured from the pilots).
/// </summary>
public static class PreambleDemodulator
{
    /// <summary>Preamble length, samples, for <paramref name="symbols"/> symbols.</summary>
    public static int Length(PreambleParameters p, int symbols) => symbols * (p.FftSize + p.GuardIntervalSamples);

    public static PreambleDecode? Decode(ReadOnlySpan<Complex> samples, PreambleParameters p)
    {
        var first = PreambleSymbolLayout.For(p.FftSize, p.GuardIntervalSamples, p.PilotDx, 4);
        if (samples.Length < Length(p, 1))
            return null;
        var (cells0, weights0, snr) = Demodulate(samples, first, 0);
        var basicFec = L1Fec.For(false, p.L1BasicMode);
        var basicResult = basicFec.Decode(cells0, weights0);
        if (basicResult is null || L1Basic.Parse(basicResult.Bits) is not { } basic)
            return null;

        int symbols = basic.PreambleSymbols;
        PreambleDecode Partial(string problem) => new(basic, null, symbols, snr, problem, basicResult);
        if (basic.DetailMode is not int detailMode)
            return Partial("reserved L1-Detail FEC type");
        if ((basic.PaprReduction & 1) != 0 && symbols > 1)
            return Partial("tone reservation in preamble symbols after the first is not supported");
        if (samples.Length < Length(p, symbols))
            return Partial("preamble cut short");

        var layouts = PreambleMapping.Layouts(p, symbols, basic.PreambleReducedCarriers);
        var allCells = new List<Complex>(cells0[basicFec.Cells..]);
        var allWeights = new List<float>(weights0[basicFec.Cells..]);
        for (int l = 1; l < symbols; l++)
        {
            var (c, w, _) = Demodulate(samples[(l * (p.FftSize + p.GuardIntervalSamples))..], layouts[l], l);
            allCells.AddRange(c);
            allWeights.AddRange(w);
        }
        int total = basic.L1DetailTotalCells;
        if (total > allCells.Count)
            return Partial("L1-Detail is larger than the preamble");
        var detailCells = PreambleMapping.DeinterleaveDetail(allCells.GetRange(0, total), symbols);
        var detailWeights = PreambleMapping.DeinterleaveDetail(allWeights.GetRange(0, total), symbols);
        var bits = L1Fec.DecodeDetail(detailCells, detailWeights, basic.L1DetailSizeBytes, detailMode);
        if (bits is null)
            return Partial("L1-Detail FEC failed");
        var detail = L1Detail.Parse(bits, basic);
        if (detail is null)
            return Partial("L1-Detail CRC failed");
        var payload = new SoftCell[allCells.Count - total];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = new SoftCell(allCells[total + i], allWeights[total + i]);
        return new(basic, detail, symbols, snr, null, basicResult) { Payload = payload };
    }

    /// <summary>
    /// One symbol: FFT after the guard interval (backed off by a quarter of it), channel estimate
    /// from the pilots, equalised data cells in framing order with their reliabilities.
    /// </summary>
    public static (Complex[] Cells, float[] Weights, double SnrDb) Demodulate(ReadOnlySpan<Complex> samples, PreambleSymbolLayout layout, int symbolIndex)
    {
        int n = layout.FftSize;
        int start = layout.GuardInterval - (layout.GuardInterval / 4);
        var y = Ofdm.Forward(samples.Slice(start, n));

        var refs = layout.PilotValues();
        var raw = refs.Select(r => y[layout.Bin(r.Carrier)] / r.Value).ToArray();

        // Residual delay: the phase step per carrier across neighbouring preamble pilots.
        Complex step = Complex.Zero;
        var pilots = layout.Pilots;
        for (int i = 1; i < pilots.Length; i++)
            step += y[layout.Bin(pilots[i])] * Complex.Conjugate(y[layout.Bin(pilots[i - 1])])
                * Math.Sign(PilotSign(layout, pilots[i]) * PilotSign(layout, pilots[i - 1]));
        double theta = Math.Atan2(step.Imaginary, step.Real) / layout.Dx;

        var carriers = refs.Select(r => r.Carrier).ToArray();
        var flat = new Complex[raw.Length];
        for (int i = 0; i < raw.Length; i++)
            flat[i] = raw[i] * Complex.FromPolarCoordinates(1, -theta * carriers[i]);

        // Light smoothing (three references), then linear interpolation.
        var smooth = new Complex[flat.Length];
        for (int i = 0; i < flat.Length; i++)
        {
            int a = Math.Max(0, i - 1), b = Math.Min(flat.Length - 1, i + 1);
            Complex s = 0;
            for (int j = a; j <= b; j++) s += flat[j];
            smooth[i] = s / (b - a + 1);
        }

        // Noise from the preamble pilots' second difference.
        double noise = 0;
        int count = 0;
        double pilotPower = Math.Pow(2 * layout.PilotAmplitude * 0.5, 2);
        var pilotIndex = Enumerable.Range(0, carriers.Length).Where(i => carriers[i] % layout.Dx == 0).ToArray();
        for (int i = 1; i + 1 < pilotIndex.Length; i++)
        {
            var e = flat[pilotIndex[i]] - ((flat[pilotIndex[i - 1]] + flat[pilotIndex[i + 1]]) / 2);
            noise += (e.Real * e.Real) + (e.Imaginary * e.Imaginary);
            count++;
        }
        noise = Math.Max(1e-12, noise / Math.Max(1, count) * pilotPower / 1.5);
        double signal = smooth.Average(h => (h.Real * h.Real) + (h.Imaginary * h.Imaginary));

        var cells = new Complex[layout.DataCells];
        var weights = new float[layout.DataCells];
        int r = 0;
        for (int i = 0; i < layout.DataCells; i++)
        {
            int k = layout.DataCarriers[i];
            while (r + 1 < carriers.Length && carriers[r + 1] < k) r++;
            int r2 = Math.Min(r + 1, carriers.Length - 1);
            double f = r2 == r ? 0 : (double)(k - carriers[r]) / (carriers[r2] - carriers[r]);
            var h = ((smooth[r] * (1 - f)) + (smooth[r2] * f)) * Complex.FromPolarCoordinates(1, theta * k);
            double h2 = (h.Real * h.Real) + (h.Imaginary * h.Imaginary);
            cells[i] = h2 > 0 ? y[layout.Bin(k)] / h : Complex.Zero;
            weights[i] = (float)(h2 / noise);
        }

        var x = FrequencyInterleaver.Deinterleave(cells, layout.FftSize, symbolIndex);
        var w = FrequencyInterleaver.Deinterleave(weights, layout.FftSize, symbolIndex);
        return (x, w, 10 * Math.Log10(signal / noise));
    }

    private static double PilotSign(PreambleSymbolLayout layout, int k) => 0.5 - Reference(layout)[k];

    private static readonly ConcurrentDictionary<int, byte[]> References = new();

    private static byte[] Reference(PreambleSymbolLayout layout) =>
        References.GetOrAdd(layout.Carriers, PreambleSymbolLayout.ReferenceSequence);
}
