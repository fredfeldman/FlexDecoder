using System.Numerics;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>L1 signalling protection (A/322 §6.5) and the L1 field syntax (§9.2, §9.3).</summary>
public sealed class L1FecTests
{
    [Fact]
    public void Scrambler_starts_with_the_a322_sequence()
    {
        // A/322 §5.2.3: "1100 0000 0110 1101 0011 1111 …"
        var expected = "110000000110110100111111".Select(c => (byte)(c - '0')).ToArray();
        Assert.Equal(expected, L1Scrambler.Sequence(24));
        // The register comes round only after 2^16 − 1 steps (primitive polynomial).
        var s = L1Scrambler.Sequence(8 * 65535 + 64);
        Assert.Equal(s.AsSpan(0, 64).ToArray(), s.AsSpan(8 * 65535, 64).ToArray());
    }

    [Fact]
    public void Bch_generator_has_the_24_consecutive_roots_of_a_t12_code()
    {
        Assert.Equal(169, Bch16200.Generator.Length);
        for (int j = 1; j <= 24; j++)
            Assert.Equal(0, Bch16200.GeneratorAt(j));
        Assert.NotEqual(0, Bch16200.GeneratorAt(25));
    }

    [Theory]
    [InlineData(200, 0)]
    [InlineData(200, 12)]
    [InlineData(6312, 12)]
    [InlineData(1000, 7)]
    public void Bch_corrects_up_to_12_errors(int length, int errors)
    {
        var random = new Random(length + errors);
        var message = Enumerable.Range(0, length).Select(_ => (byte)random.Next(2)).ToArray();
        var word = Bch16200.Encode(message);
        var damaged = (byte[])word.Clone();
        foreach (int i in Enumerable.Range(0, word.Length).OrderBy(_ => random.Next()).Take(errors))
            damaged[i] ^= 1;
        Assert.Equal(errors, Bch16200.Correct(damaged));
        Assert.Equal(word, damaged);
    }

    [Fact]
    public void Ldpc_encoders_meet_their_own_parity_checks()
    {
        var random = new Random(4);
        foreach (var code in new[] { LdpcCode.Rate3Of15, LdpcCode.Rate6Of15 })
        {
            var info = Enumerable.Range(0, code.K).Select(_ => (byte)random.Next(2)).ToArray();
            var c = code.Encode(info);
            Assert.True(code.IsCodeword(c));
            Assert.Equal(info, c.AsSpan(0, code.K).ToArray());
            c[code.K + 17] ^= 1;
            Assert.False(code.IsCodeword(c));
        }
    }

    [Fact]
    public void L1_basic_cell_counts_match_table_6_17()
    {
        Assert.Equal([3820, 934, 484, 259, 163, 112, 69], Enumerable.Range(1, 7).Select(m => L1Fec.For(false, m).Cells));
        Assert.Equal(L1Fec.For(false, 1).Nfec + 3672, L1Fec.For(false, 1).TransmittedBits);
    }

    [Fact]
    public void Constellations_have_unit_power()
    {
        for (int mode = 1; mode <= 7; mode++)
        {
            var c = L1Mapper.Constellation(mode);
            Assert.Equal(1.0, c.Average(p => p.Magnitude * p.Magnitude), 3);
            Assert.Equal(c.Length, c.Distinct().Count());
        }
        // A/322 §6.3.4.2.1's example shape: label 1100 of a 16-NUC is −w0.
        Assert.Equal(-L1Mapper.Constellation(4)[0], L1Mapper.Constellation(4)[12]);
    }

    [Theory]
    [InlineData(false, 1, 200)]
    [InlineData(false, 4, 200)]
    [InlineData(false, 7, 200)]
    [InlineData(true, 1, 200)]
    [InlineData(true, 1, 2352)]
    [InlineData(true, 2, 3072)]
    [InlineData(true, 3, 600)]
    [InlineData(true, 5, 6312)]
    [InlineData(true, 6, 1234)]
    [InlineData(true, 7, 400)]
    public void Fec_round_trips_without_noise(bool detail, int mode, int ksig)
    {
        var random = new Random(mode * 100 + ksig);
        var bits = Enumerable.Range(0, ksig).Select(_ => (byte)random.Next(2)).ToArray();
        var fec = L1Fec.For(detail, mode, ksig);
        var cells = fec.Encode(bits);
        Assert.Equal(fec.Cells, cells.Length);
        var result = fec.Decode(cells, Enumerable.Repeat(1f, cells.Length).ToArray());
        Assert.NotNull(result);
        Assert.True(result.LdpcConverged);
        Assert.Equal(bits, result.Bits);
    }

    [Theory]
    [InlineData(1, -5.0)]
    [InlineData(2, 0.0)]
    [InlineData(3, 2.0)]
    [InlineData(4, 7.0)]
    [InlineData(5, 11.0)]
    [InlineData(6, 15.0)]
    [InlineData(7, 22.0)]
    public void L1_basic_decodes_in_noise(int mode, double snrDb)
    {
        var random = new Random(mode);
        var fec = L1Fec.For(false, mode);
        int ok = 0;
        for (int trial = 0; trial < 20; trial++)
        {
            var bits = Enumerable.Range(0, 200).Select(_ => (byte)random.Next(2)).ToArray();
            var cells = fec.Encode(bits);
            double sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2);
            var noisy = cells.Select(c => c + new Complex(sigma * Gauss(random), sigma * Gauss(random))).ToArray();
            var result = fec.Decode(noisy, Enumerable.Repeat(1f, cells.Length).ToArray());
            if (result is not null && result.Bits.SequenceEqual(bits))
                ok++;
        }
        Assert.True(ok >= 19, $"{ok}/20 decoded at {snrDb} dB");
    }

    [Fact]
    public void L1_basic_fields_round_trip_with_crc()
    {
        var basic = new L1Basic
        {
            LlsFlag = true, TimeInfoFlag = 2, PaprReduction = 0, FrameLength = 40, ExcessSamplesPerSymbol = 1234,
            NumSubframes = 0, PreambleNumSymbols = 1, PreambleReducedCarriers = 2, L1DetailSizeBytes = 41,
            L1DetailFecType = 2, L1DetailTotalCells = 4321, FirstSubFftSize = 1, FirstSubGuardInterval = 5,
            FirstSubNumOfdmSymbols = 200, FirstSubScatteredPilotPattern = 6, FirstSubScatteredPilotBoost = 4, FirstSubSbsFirst = true,
        };
        var bits = basic.ToBits();
        Assert.Equal(200, bits.Length);
        Assert.Equal(basic, L1Basic.Parse(bits));
        bits[37] ^= 1;
        Assert.Null(L1Basic.Parse(bits));
    }

    internal static double Gauss(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
