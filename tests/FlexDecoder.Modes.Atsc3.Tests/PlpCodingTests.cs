using System.Numerics;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>PLP bit-interleaved coded modulation (A/322 §6, Annexes A–C).</summary>
public sealed class PlpCodingTests
{
    public static TheoryData<int, int> AllCodes()
    {
        var data = new TheoryData<int, int>();
        foreach (int n in new[] { 16200, 64800 })
            for (int r = 2; r <= 13; r++)
                data.Add(n, r);
        return data;
    }

    [Fact]
    public void Bch_64800_generator_has_the_24_consecutive_roots_of_a_t12_code()
    {
        var code = BchCode.Normal;
        Assert.Equal(192, code.ParityBits);
        Assert.Equal(193, code.Generator.Length);
        for (int j = 1; j <= 24; j++)
            Assert.Equal(0, code.GeneratorAt(j));
        Assert.NotEqual(0, code.GeneratorAt(25));
    }

    [Theory]
    [InlineData(8448, 12)]
    [InlineData(55968, 12)]
    [InlineData(30048, 5)]
    public void Bch_64800_corrects_up_to_12_errors(int length, int errors)
    {
        var random = new Random(length + errors);
        var message = Enumerable.Range(0, length).Select(_ => (byte)random.Next(2)).ToArray();
        var word = BchCode.Normal.Encode(message);
        var damaged = (byte[])word.Clone();
        foreach (int i in Enumerable.Range(0, word.Length).OrderBy(_ => random.Next()).Take(errors))
            damaged[i] ^= 1;
        Assert.Equal(errors, BchCode.Normal.Correct(damaged));
        Assert.Equal(word, damaged);
    }

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void Every_ldpc_code_encodes_codewords_that_meet_its_checks(int n, int rate)
    {
        var code = LdpcCode.For(n, rate);
        Assert.Equal(n, code.N);
        Assert.Equal(n / 15 * rate, code.K);
        Assert.Equal(code.ParityBits, code.Checks.Length);
        Assert.Equal(LdpcCode.IsTypeA(n, rate), code.ParityInterleaverQ == 0);
        var random = new Random(n + rate);
        var info = Enumerable.Range(0, code.K).Select(_ => (byte)random.Next(2)).ToArray();
        var c = code.Encode(info);
        Assert.True(code.IsCodeword(c));
        Assert.Equal(info, c.AsSpan(0, code.K).ToArray());
        c[code.K + 5] ^= 1;
        Assert.False(code.IsCodeword(c));
    }

    [Fact]
    public void Type_a_and_b_follow_table_6_4()
    {
        int[] typeANormal = [2, 3, 4, 5, 7];
        int[] typeAShort = [2, 3, 4, 5];
        for (int r = 2; r <= 13; r++)
        {
            Assert.Equal(typeANormal.Contains(r), LdpcCode.IsTypeA(64800, r));
            Assert.Equal(typeAShort.Contains(r), LdpcCode.IsTypeA(16200, r));
        }
    }

    public static TheoryData<int, int, int> AllInterleavers()
    {
        var data = new TheoryData<int, int, int>();
        for (int r = 2; r <= 13; r++)
        {
            for (int m = 0; m <= 5; m++)
                data.Add(64800, m, r);
            for (int m = 0; m <= 3; m++)
                data.Add(16200, m, r);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(AllInterleavers))]
    public void Every_bit_interleaver_is_a_permutation(int n, int modulation, int rate)
    {
        var map = PlpBitInterleaver.Map(new PlpCoding(n, PlpOuterCode.Bch, rate, modulation));
        Assert.Equal(n, map.Length);
        var seen = new bool[n];
        foreach (int i in map)
        {
            Assert.False(seen[i]);
            seen[i] = true;
        }
    }

    [Fact]
    public void Type_a_block_interleaver_matches_the_256qam_example()
    {
        // A/322 §6.2.3.1: 256QAM, N 64800 reads v0, v7920, v15840, … and after Part 1 v63360, v63540, ….
        // With a Type A code (no parity interleaver) and the group-wise order undone, the
        // codeword bit of transmitted bit j sits in group π(v/360) at v mod 360.
        var coding = new PlpCoding(64800, PlpOuterCode.Bch, 2, 3);
        Assert.False(PlpBitInterleaver.BlockTypeB(64800, 3, 2));
        var map = PlpBitInterleaver.Map(coding);
        int[] v = [0, 7920, 15840, 23760, 31680, 39600, 47520, 55440, 1, 7921];
        // Group-wise and parity steps move whole 360-bit groups, so the offsets within a group stay.
        for (int j = 0; j < v.Length; j++)
            Assert.Equal(v[j] % 360, map[j] % 360);
        Assert.Equal(63360 % 360, map[63360] % 360);
        Assert.Equal(63540 % 360, map[63361] % 360);
    }

    public static TheoryData<int, int> AllConstellations()
    {
        var data = new TheoryData<int, int>();
        for (int m = 0; m <= 5; m++)
            for (int r = 2; r <= 13; r++)
                data.Add(m, r);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllConstellations))]
    public void Constellations_have_unit_power_and_invert(int modulation, int rate)
    {
        var c = PlpConstellation.For(modulation, rate);
        var points = c.Points();
        Assert.Equal(1 << c.BitsPerCell, points.Length);
        double power = points.Average(p => (p.Real * p.Real) + (p.Imaginary * p.Imaginary));
        Assert.InRange(power, 0.99, 1.01);
        // Low-rate NUCs merge some points on purpose, so only ask that no bit decides the wrong way.
        var weights = Enumerable.Repeat(1f, points.Length).ToArray();
        var llr = new float[points.Length * c.BitsPerCell];
        c.Demap(points, weights, llr);
        for (int label = 0; label < points.Length; label++)
            for (int i = 0; i < c.BitsPerCell; i++)
            {
                int bit = (label >> (c.BitsPerCell - 1 - i)) & 1;
                Assert.True(bit == 0 ? llr[(label * c.BitsPerCell) + i] >= 0 : llr[(label * c.BitsPerCell) + i] <= 0);
            }
    }

    [Fact]
    public void Nuc_examples_from_the_standard()
    {
        // §6.3.4.2.1: 16QAM rate 6/15, cell 1100 → −w0 = −0.5115 − j1.2092.
        var p16 = PlpConstellation.For(1, 6).Point([1, 1, 0, 0]);
        Assert.Equal(-0.5115, p16.Real, 4);
        Assert.Equal(-1.2092, p16.Imaginary, 4);

        // §6.3.4.3.1: 1024QAM rate 6/15, cell 0010011100 → Re u11 = 0.7196, Im u3 = 0.1295.
        var p1024 = PlpConstellation.For(4, 6).Point([0, 0, 1, 0, 0, 1, 1, 1, 0, 0]);
        Assert.Equal(0.7196, p1024.Real, 4);
        Assert.Equal(0.1295, p1024.Imaginary, 4);

        // QPSK, Table C.1.1: 01 → (−1 + j)/√2.
        var q = PlpConstellation.For(0, 2).Point([0, 1]);
        Assert.Equal(-1 / Math.Sqrt(2), q.Real, 6);
        Assert.Equal(1 / Math.Sqrt(2), q.Imaginary, 6);
    }

    // SNRs (Es/N0) a little above where each code works on AWGN with this max-log / min-sum receiver.
    [Theory]
    [InlineData(16200, 0, 0, 2, -3.0)]   // BCH 16K QPSK 2/15 (Type A code)
    [InlineData(16200, 2, 1, 7, 7.5)]    // CRC 16K 16QAM 7/15
    [InlineData(16200, 4, 3, 10, 18.0)]  // 16K LDPC only, 256QAM 10/15
    [InlineData(16200, 0, 0, 13, 10.0)]  // BCH 16K QPSK 13/15
    [InlineData(64800, 1, 0, 3, -1.5)]   // BCH 64K QPSK 3/15
    [InlineData(64800, 1, 0, 13, 9.0)]   // BCH 64K QPSK 13/15
    [InlineData(64800, 1, 2, 8, 12.0)]   // BCH 64K 64QAM 8/15
    [InlineData(64800, 3, 3, 13, 24.0)]  // CRC 64K 256QAM 13/15
    [InlineData(64800, 1, 4, 11, 25.0)]  // BCH 64K 1024QAM 11/15
    [InlineData(64800, 1, 5, 10, 27.0)]  // BCH 64K 4096QAM 10/15
    [InlineData(64800, 3, 5, 13, 34.0)]  // CRC 64K 4096QAM 13/15
    [InlineData(16200, 2, 2, 10, 16.0)]  // CRC 16K 64QAM 10/15
    [InlineData(64800, 1, 3, 11, 20.0)]  // BCH 64K 256QAM 11/15
    public void Fec_blocks_round_trip_through_noise(int n, int fecType, int mod, int rate, double snrDb)
    {
        var coding = PlpCoding.From(fecType, mod, rate - 2)!;
        Assert.Equal(n, coding.NInner);
        var codec = PlpBlockCodec.For(coding);
        var random = new Random(n + mod + rate);
        var packet = new byte[coding.PayloadBytes];
        random.NextBytes(packet);
        var cells = codec.Encode(packet);
        Assert.Equal(n / coding.BitsPerCell, cells.Length);

        double sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2);
        var noisy = cells.Select(c => c + new Complex(sigma * Gaussian(random), sigma * Gaussian(random))).ToArray();
        var weights = Enumerable.Repeat((float)(1 / (2 * sigma * sigma)), cells.Length).ToArray();
        var result = codec.Decode(noisy, weights);
        Assert.True(result.OuterOk, $"{coding.Describe()} at {snrDb:0.0} dB");
        Assert.Equal(packet, result.Packet);
    }

    [Fact]
    public void Payload_sizes_match_tables_6_1_and_6_2()
    {
        Assert.Equal(8448, PlpCoding.From(1, 0, 0)!.PayloadBits);
        Assert.Equal(56128, PlpCoding.From(3, 0, 11)!.PayloadBits);
        Assert.Equal(43200, PlpCoding.From(5, 0, 8)!.PayloadBits);
        Assert.Equal(1992, PlpCoding.From(0, 0, 0)!.PayloadBits);
        Assert.Equal(14008, PlpCoding.From(2, 0, 11)!.PayloadBits);
        Assert.Equal(6480, PlpCoding.From(4, 0, 4)!.PayloadBits);
        Assert.Null(PlpCoding.From(0, 4, 4)); // 1024QAM needs 64K LDPC
    }

    internal static double Gaussian(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
