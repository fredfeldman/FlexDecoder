using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>The bootstrap's sequences, signalling and waveform against A/321 and A/322.</summary>
public sealed class BootstrapTests
{
    [Fact]
    public void Pn_output_starts_with_the_seeds_low_bit_and_never_repeats_within_a_bootstrap()
    {
        // p(0) is r0 of the seed, 0x019D for version 0.0, then r0 after each clock: 0x019D = …1 1001 1101.
        // x^16+x^15+x^14+x+1 is not primitive: from this seed the register state comes round after
        // 63457 clocks, far more than the 749 bits each of the (at most 8) symbols takes.
        var pn = Bootstrap.PnSequence(0x019D, 63457 + 40);
        Assert.Equal(1, pn[0]);
        Assert.Equal(0, pn[1]);
        Assert.Equal(1, pn[2]);
        Assert.Equal(pn.AsSpan(0, 40).ToArray(), pn.AsSpan(63457, 40).ToArray());
        Assert.NotEqual(pn.AsSpan(0, 40).ToArray(), pn.AsSpan(1000, 40).ToArray());
    }

    [Fact]
    public void Seeds_and_roots_are_those_of_a321_tables_6_1_and_6_6()
    {
        Assert.Equal(0x019D, Bootstrap.PnSeed(0, 0));
        Assert.Equal(0x00EC, Bootstrap.PnSeed(0, 7));
        Assert.Equal(0xF110, Bootstrap.PnSeed(1, 0));
        Assert.Equal(0xA216, Bootstrap.PnSeed(1, 7));
        Assert.Equal(137, Bootstrap.ZcRoot(0));
        Assert.Equal(197, Bootstrap.ZcRoot(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Bootstrap.ZcRoot(2));
    }

    [Fact]
    public void Sequences_have_1498_unit_subcarriers_dc_null_and_mirror_symmetry()
    {
        var s = Bootstrap.Sequences(0, 0);
        for (var n = 0; n < 4; n++)
        {
            Assert.Equal(1498, s[n].Count(v => Math.Abs(v.Magnitude - 1) < 1e-9));
            Assert.Equal(Complex.Zero, s[n][0]);
            Assert.Equal(Complex.Zero, s[n][750]);
            Assert.Equal(Complex.Zero, s[n][2048 - 750]);
            for (var k = 1; k <= Bootstrap.HalfWidth; k++)
            {
                // A/321 §5.2.3: the ZC·PN product is symmetric about DC.
                Assert.True((s[n][k] - s[n][2048 - k]).Magnitude < 1e-9, $"symbol {n} subcarrier {k}");
            }
        }

        // The ZC sequence is the same in every symbol and the PN sequence advances: the symbols
        // differ only in the signs of some subcarriers.
        var flipped = Enumerable.Range(1, Bootstrap.HalfWidth).Count(k => (s[0][k] + s[1][k]).Magnitude < 1e-9);
        var same = Enumerable.Range(1, Bootstrap.HalfWidth).Count(k => (s[0][k] - s[1][k]).Magnitude < 1e-9);
        Assert.Equal(Bootstrap.HalfWidth, flipped + same);
        Assert.InRange(flipped, 300, 450);
    }

    [Fact]
    public void Relative_shift_follows_a321_5_3_2_and_reads_back_within_its_tolerance()
    {
        // b0 = 1 alone: m10 … m3 all 1 (each is the XOR of b0 … b(10−i)), m2 = 1.
        Assert.Equal(0b111_1111_1100, Bootstrap.RelativeShift(0b1000_0000));
        Assert.Equal(0b000_0000_0100, Bootstrap.RelativeShift(0));
        Assert.Equal(0b000_0000_1100, Bootstrap.RelativeShift(1));
        for (var value = 0; value < 256; value++)
        {
            var shift = Bootstrap.RelativeShift(value);
            for (var error = -4; error <= 3; error++)
            {
                Assert.Equal(value, Bootstrap.ValueFromShift(shift + error));
            }
        }
    }

    [Theory]
    [InlineData(0, 50, 100)]
    [InlineData(7, 400, 500)]
    [InlineData(10, 700, 800)]   // A/321's own example
    [InlineData(16, 1300, 1500)]
    [InlineData(24, 2900, 3300)]
    [InlineData(30, 5300, 5700)]
    public void Min_time_to_next_follows_table_6_3(int x, int min, int max)
    {
        var info = new BootstrapInfo(0, 0, 0, x, 0, 0, 2, 0);
        Assert.Equal(min, info.MinTimeToNextMs);
        Assert.Equal(max, info.MaxTimeToNextMs);
    }

    [Fact]
    public void Post_bootstrap_rate_is_n_plus_16_times_384_khz()
    {
        Assert.Equal(6_912_000, new BootstrapInfo(0, 0, 0, 0, 0, 0, 2, 0).PostBootstrapSampleRateHz);
        Assert.Equal(8_064_000, new BootstrapInfo(0, 0, 0, 0, 1, 0, 5, 0).PostBootstrapSampleRateHz);
        Assert.Equal(9_216_000, new BootstrapInfo(0, 0, 0, 0, 2, 0, 8, 0).PostBootstrapSampleRateHz);
        Assert.Null(new BootstrapInfo(0, 0, 0, 0, 0, 0, 81, 0).PostBootstrapSampleRateHz);
        Assert.Equal((2 + 10) * 384_000.0, new BootstrapInfo(1, 0, 0, 0, 0, 0, 2, 0).PostBootstrapSampleRateHz);
    }

    [Fact]
    public void Preamble_structure_follows_a322_table_h_1_1()
    {
        Assert.Equal(new PreambleParameters(8192, 192, 16, 1), PreambleParameters.FromStructure(0));
        Assert.Equal(new PreambleParameters(8192, 1536, 4, 3), PreambleParameters.FromStructure(27));
        Assert.Equal(new PreambleParameters(16384, 192, 32, 1), PreambleParameters.FromStructure(35));
        Assert.Equal(new PreambleParameters(16384, 4096, 3, 5), PreambleParameters.FromStructure(89));
        Assert.Equal(new PreambleParameters(32768, 3072, 3, 1), PreambleParameters.FromStructure(135));
        Assert.Equal(new PreambleParameters(32768, 4864, 3, 5), PreambleParameters.FromStructure(159));
        Assert.Null(PreambleParameters.FromStructure(160));
        Assert.Null(PreambleParameters.FromStructure(255));
        for (var i = 0; i < 160; i++)
        {
            Assert.Equal(i, PreambleParameters.FromStructure(i)!.ToStructure());
        }

        var p = PreambleParameters.FromStructure(27)!;
        Assert.Equal("GI6_1536", p.GuardIntervalName);
        Assert.Equal("8K FFT, GI6_1536, Dx 4, L1-Basic mode 3 (QPSK, LDPC 3/15)", p.ToString());
        Assert.Equal(484, p.L1BasicCells);
        Assert.Equal("GI12_4864", PreambleParameters.FromStructure(159)!.GuardIntervalName);
    }

    [Fact]
    public void Symbol_values_carry_the_fields_in_table_order()
    {
        var info = new BootstrapInfo(0, 0, EaWakeUp1: 1, MinTimeToNext: 0b10110, SystemBandwidth: 0b01, EaWakeUp2: 0, BsrCoefficient: 0b0000010, PreambleStructure: 0xA5);
        Assert.Equal([0b1_10110_01, 0b0_0000010, 0xA5], info.SymbolValues);
        Assert.Equal(info, BootstrapInfo.FromSymbolValues(0, 0, info.SymbolValues, 4));
        Assert.Equal(1, info.EaWakeUp); // A/331 G.2: ea_wake_up_1 is the low bit
        Assert.Equal("01", info.EaWakeUpBits);
        Assert.Equal(2, (info with { EaWakeUp1 = 0, EaWakeUp2 = 1 }).EaWakeUp);
    }

    [Fact]
    public void Waveform_has_the_cab_and_bca_structure()
    {
        var info = new BootstrapInfo(0, 0, 0, 10, 0, 1, 2, 27);
        var w = BootstrapModulator.Generate(info);
        Assert.Equal(4 * 3072 * 2, w.Length);
        var power = w.Select(v => (double)v * v).Sum() / (w.Length / 2);
        Assert.InRange(power, 0.95, 1.05);

        Complex At(int t) => new(w[2 * t], w[(2 * t) + 1]);

        // Symbol 0 (CAB): C is the end of A; B is the end of A times e^(j2πt/2048).
        for (var t = 0; t < 520; t++)
        {
            Assert.True((At(t) - At(520 + 1528 + t)).Magnitude < 1e-5);
        }

        for (var t = 2568; t < 3072; t++)
        {
            // A(t − 1024) is sample 520 + (t − 1024) of the symbol.
            var expected = At(520 + (t - 1024)) * Complex.FromPolarCoordinates(1, 2 * Math.PI * t / 2048);
            Assert.True((At(t) - expected).Magnitude < 1e-5);
        }

        // Symbol 1 (BCA): C (504…1023) is the end of A (A starts at 1024).
        var s1 = 3072;
        for (var t = 504; t < 1024; t++)
        {
            Assert.True((At(s1 + t) - At(s1 + 1024 + 1024 + t)).Magnitude < 1e-5);
        }

        // Symbol 0's part A is (1/√1498)·IFFT(s_0), unshifted: its FFT is s_0 · 2048/√1498.
        var a = new float[4096];
        Array.Copy(w, 2 * 520, a, 0, 4096);
        new Fft(2048).Forward(a);
        var s0 = Bootstrap.Sequences(0, 0)[0];
        var scale = 2048 / Math.Sqrt(1498);
        for (var k = 1; k < 750; k++)
        {
            var x = new Complex(a[2 * k], a[(2 * k) + 1]) / scale;
            Assert.True((x - s0[k]).Magnitude < 1e-3, $"subcarrier {k}");
        }
    }
}
