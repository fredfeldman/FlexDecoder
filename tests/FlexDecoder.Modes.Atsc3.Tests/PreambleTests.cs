using System.Numerics;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>Preamble OFDM (A/322 §7.2.5, §7.3, §8.1) and L1 signalling end to end.</summary>
public sealed class PreambleTests
{
    /// <summary>A/322 Table 7.2: data cells per preamble symbol for C_red_coeff 0–4.</summary>
    public static TheoryData<int, int, int, int, int, int, int> Table72 => new()
    {
        { 8192, 16, 6432, 6342, 6253, 6164, 6075 },
        { 8192, 8, 6000, 5916, 5833, 5750, 5667 },
        { 8192, 6, 5712, 5632, 5553, 5474, 5395 },
        { 8192, 4, 5136, 5064, 4993, 4922, 4851 },
        { 8192, 3, 4560, 4496, 4433, 4370, 4307 },
        { 16384, 32, 13296, 13110, 12927, 12742, 12558 },
        { 16384, 16, 12864, 12684, 12507, 12328, 12150 },
        { 16384, 12, 12576, 12400, 12227, 12052, 11878 },
        { 16384, 8, 12000, 11832, 11667, 11500, 11334 },
        { 16384, 6, 11424, 11264, 11107, 10948, 10790 },
        { 16384, 4, 10272, 10128, 9987, 9844, 9702 },
        { 16384, 3, 9120, 8992, 8867, 8740, 8614 },
        { 32768, 32, 26592, 26220, 25854, 25484, 25116 },
        { 32768, 24, 26304, 25936, 25574, 25208, 24844 },
        { 32768, 16, 25728, 25368, 25014, 24656, 24300 },
        { 32768, 12, 25152, 24800, 24454, 24104, 23756 },
        { 32768, 8, 24000, 23664, 23334, 23000, 22668 },
        { 32768, 6, 22848, 22528, 22214, 21896, 21580 },
        { 32768, 3, 18240, 17984, 17734, 17480, 17228 },
    };

    [Theory]
    [MemberData(nameof(Table72))]
    public void Data_cells_match_table_7_2(int fft, int dx, int c0, int c1, int c2, int c3, int c4)
    {
        int[] expected = [c0, c1, c2, c3, c4];
        for (int reduction = 0; reduction <= 4; reduction++)
            Assert.Equal(expected[reduction], PreambleSymbolLayout.For(fft, 192, dx, reduction).DataCells);
    }

    [Fact]
    public void Common_continual_pilot_counts_match_table_8_4()
    {
        // Table 8.4 counts every common CP inside NoC, including any that share a preamble pilot carrier.
        int[][] expected = [[48, 48, 47, 46, 45], [96, 96, 93, 92, 90], [192, 192, 186, 184, 180]];
        int[] ffts = [8192, 16384, 32768];
        for (int f = 0; f < 3; f++)
            for (int reduction = 0; reduction <= 4; reduction++)
            {
                // D_X = 1000 puts no preamble pilot on any CP but carrier 0.
                var layout = PreambleSymbolLayout.For(ffts[f], 192, 1000, reduction);
                Assert.Equal(expected[f][reduction], layout.ContinualPilots.Length);
            }
    }

    [Fact]
    public void Reference_sequence_starts_as_a322_says()
    {
        var expected = "110110000000000101000000".Select(c => (byte)(c - '0')).ToArray();
        Assert.Equal(expected, PreambleSymbolLayout.ReferenceSequence(24));
    }

    [Theory]
    [InlineData(8192, 4560)]
    [InlineData(16384, 12576)]
    [InlineData(32768, 25152)]
    public void Frequency_interleaver_is_a_permutation_that_inverts(int fft, int cells)
    {
        for (int symbol = 0; symbol < 4; symbol++)
        {
            var h = FrequencyInterleaver.Addresses(fft, symbol, cells);
            Assert.Equal(cells, h.Distinct().Count());
            Assert.True(h.All(a => a >= 0 && a < cells));
            var x = Enumerable.Range(0, cells).ToArray();
            Assert.Equal(x, FrequencyInterleaver.Deinterleave(FrequencyInterleaver.Interleave(x, fft, symbol), fft, symbol));
            Assert.NotEqual(x, FrequencyInterleaver.Interleave(x, fft, symbol));
        }
        Assert.NotEqual(FrequencyInterleaver.Addresses(fft, 0, cells), FrequencyInterleaver.Addresses(fft, 2, cells));
    }

    [Fact]
    public void Detail_block_interleaver_inverts()
    {
        var x = Enumerable.Range(0, 1003).ToArray();
        var y = PreambleMapping.InterleaveDetail(x, 3);
        Assert.Equal(1, y[334]); // column 1 starts after the 334 rows of column 0
        Assert.Equal(x, PreambleMapping.DeinterleaveDetail(y, 3));
    }

    [Theory]
    [InlineData(0x00, 1, 2)]   // 8K GI1_192 Dx 16, L1-Basic mode 1; L1-Detail mode 2
    [InlineData(0x1B, 3, 1)]   // 8K GI6_1536 Dx 4, L1-Basic mode 3
    [InlineData(0x47, 4, 5)]   // 16K GI8_2432 Dx 3, L1-Basic mode 2
    [InlineData(0x88, 2, 7)]   // 32K GI9_3072 Dx 3, L1-Basic mode 2
    public void Frame_decodes_cleanly(int structure, int detailFecType, int seed)
    {
        var info = TestFrames.Info(structure);
        var (basic, detail) = TestFrames.Signalling(info, detailFecType, seed);
        var (samples, start) = PreambleModulator.Frame(info, basic, detail, seed);
        var decoded = PreambleDemodulator.Decode(samples.AsSpan(start), info.Preamble!);
        Assert.NotNull(decoded);
        Assert.Null(decoded.DetailProblem);
        Assert.Equal(basic, decoded.Basic);
        Assert.Equal(detail.ToBits(basic), decoded.Detail!.ToBits(decoded.Basic));
        Assert.True(decoded.SnrDb > 30, $"SNR {decoded.SnrDb:0.0} dB");
    }

    [Fact]
    public void Frame_decodes_with_noise_timing_error_and_multipath()
    {
        var info = TestFrames.Info(0x00);
        var (basic, detail) = TestFrames.Signalling(info, 1, 9);
        var (samples, start) = PreambleModulator.Frame(info, basic, detail, 9);
        var random = new Random(9);
        var received = TestFrames.Channel(samples, 5.0, random, [(0, 1.0), (7, 0.4), (40, 0.2)]);
        var decoded = PreambleDemodulator.Decode(received.AsSpan(start - 20), info.Preamble!);
        Assert.NotNull(decoded);
        Assert.Null(decoded.DetailProblem);
        Assert.Equal(detail.ToBits(basic), decoded.Detail!.ToBits(decoded.Basic));
        Assert.InRange(decoded.SnrDb, 1, 9);
    }
}

/// <summary>Frames and channels for the stage 2 tests.</summary>
internal static class TestFrames
{
    public static BootstrapInfo Info(int structure, int bsr = 2) => new(0, 0, 0, 3, 0, 0, bsr, structure);

    public static (L1Basic, L1Detail) Signalling(BootstrapInfo info, int detailFecType, int seed, int plps = 2, int subframes = 1)
    {
        var random = new Random(seed);
        var p = info.Preamble!;
        var basic = new L1Basic
        {
            LlsFlag = true,
            TimeInfoFlag = 1,
            FrameLength = 40,
            NumSubframes = subframes - 1,
            PreambleReducedCarriers = random.Next(3),
            L1DetailFecType = detailFecType,
            FirstSubFftSize = p.FftSize switch { 8192 => 0, 16384 => 1, _ => 2 },
            FirstSubGuardInterval = 3,
            FirstSubNumOfdmSymbols = 70,
            FirstSubScatteredPilotPattern = 6,
            FirstSubScatteredPilotBoost = 4,
        };
        var detail = new L1Detail { Version = 0, TimeSec = 1_765_000_000 + seed, TimeMsec = 123, Bsid = 0x1234 + seed };
        for (int s = 0; s < subframes; s++)
        {
            var sub = new L1DetailSubframe { FftSize = 1, GuardInterval = 4, NumOfdmSymbols = 50, ScatteredPilotPattern = 2, FrequencyInterleaver = true };
            for (int j = 0; j < plps; j++)
            {
                sub.Plps.Add(new L1DetailPlp
                {
                    Id = j, LlsFlag = j == 0, Start = j * 100_000, Size = 100_000 - (j * 7), FecType = 1,
                    Mod = random.Next(4), Cod = random.Next(12), TiMode = j % 3, CtiDepth = 2, CtiStartRow = 5,
                    HtiNumTiBlocks = 1, HtiNumFecBlocksMax = 40, HtiNumFecBlocks = [37],
                });
            }
            detail.Subframes.Add(sub);
        }
        return (basic, detail);
    }

    /// <summary>Multipath (delay in samples, gain), then complex Gaussian noise at <paramref name="snrDb"/> against unit signal power.</summary>
    public static Complex[] Channel(Complex[] x, double snrDb, Random random, (int Delay, double Gain)[] paths)
    {
        double norm = Math.Sqrt(paths.Sum(p => p.Gain * p.Gain));
        double sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2);
        var y = new Complex[x.Length];
        for (int t = 0; t < x.Length; t++)
        {
            Complex s = 0;
            foreach (var (d, g) in paths)
                if (t >= d) s += x[t - d] * g / norm;
            y[t] = s + new Complex(sigma * L1FecTests.Gauss(random), sigma * L1FecTests.Gauss(random));
        }
        return y;
    }
}
