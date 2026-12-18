using System.Numerics;
using System.Text;
using System.Text.Json;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlTests
{
    // ---- Values from the standard ----

    [Fact]
    public void Scrambler_matches_the_published_pattern()
    {
        var bits = string.Concat(HfdlPhy.Scrambler.Select(b => (char)('0' + b)));
        var hex = string.Concat(Enumerable.Range(0, 30).Select(i => Convert.ToInt32(bits.Substring(i * 4, 4), 2).ToString("X")));

        Assert.Equal("131BC4250F8C15EFCD6AEC996E2368", hex);
    }

    [Fact]
    public void M2_codes_match_the_mode_table()
    {
        // First 15 symbols of each shifted M sequence, as tabulated for the eight modes.
        var expected = new Dictionary<HfdlMode, string>
        {
            [new(300, false)] = "011000001010101", [new(600, false)] = "101011010010010",
            [new(1200, false)] = "101000011111110", [new(1800, false)] = "111101110110111",
            [new(300, true)] = "101110000100110", [new(600, true)] = "100100011010100",
            [new(1200, true)] = "001010011110010", [new(1800, true)] = "111010001011001",
        };

        foreach (var (mode, m2) in expected)
        {
            var shift = HfdlPhy.ShiftOf(mode);
            Assert.Equal(m2, string.Concat(Enumerable.Range(0, 15).Select(j => (char)('0' + HfdlPhy.MShifted(shift, j)))));
        }
    }

    [Fact]
    public void Interleaver_matches_the_worked_example()
    {
        // 1200 bps, 1.8 s: 108 columns. Chip 1 is read from row 1, column 91; chip 2 from row 2, column 74.
        var mode = new HfdlMode(1200, false);
        Assert.Equal(108, mode.InterleaverColumns);
        Assert.Equal((40 * 91) + ((9 * 1) % 40), HfdlCoding.EncoderIndexOf(1, mode));
        Assert.Equal((40 * 74) + ((9 * 2) % 40), HfdlCoding.EncoderIndexOf(2, mode));
    }

    [Fact]
    public void Crc_is_crc16_x25()
    {
        Assert.Equal(0x906E, HfdlCoding.Crc16(Encoding.ASCII.GetBytes("123456789")));
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Mode_sizes_fill_the_burst_exactly(HfdlMode mode)
    {
        Assert.Equal(mode.DataSymbols * mode.BitsPerSymbol, mode.InterleaverColumns * 40);
        Assert.Equal(mode.Chips, mode.EncoderBits * 2 * mode.Repetition);
        // Table: user + flush + fill bits per burst.
        var expectedBits = (mode.BitRate, mode.LongInterleaver) switch
        {
            (300, false) => 540, (600, false) => 1080, (1200, false) => 2160, (1800, false) => 3240,
            (300, true) => 1260, (600, true) => 2520, (1200, true) => 5040, _ => 7560,
        };
        Assert.Equal(expectedBits, mode.EncoderBits);
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Interleaver_is_a_permutation(HfdlMode mode)
    {
        var seen = new bool[mode.Chips];
        for (var k = 0; k < mode.Chips; k++)
        {
            var w = HfdlCoding.EncoderIndexOf(k, mode);
            Assert.False(seen[w]);
            seen[w] = true;
        }
    }

    // ---- FEC ----

    [Fact]
    public void Viterbi_corrects_noisy_chips()
    {
        var random = new Random(5);
        var bits = new byte[600];
        for (var i = 0; i < 590; i++)
        {
            bits[i] = (byte)random.Next(2);
        }

        var chips = ConvolutionalCode.Encode(bits);
        var soft = chips.Select(c => (float)((c == 0 ? 1 : -1) + (0.8 * Gaussian(random)))).ToArray();

        Assert.Equal(bits, ConvolutionalCode.Decode(soft, bits.Length));
    }

    // ---- Whole bursts ----

    public static TheoryData<HfdlMode> AllModes() => [.. HfdlPhy.ModeByShift.Values];

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Decodes_a_synthetic_squitter_in_every_mode(HfdlMode mode)
    {
        var octets = Spdu(mode, seed: mode.BitRate + (mode.LongInterleaver ? 1 : 0));
        var iq = Modulate(octets, mode, offsetHz: 23, noisePower: 0.002, rate: 12_000);

        var result = new HfdlBurstDecoder().Decode(iq, 12_000);

        Assert.True(result.Synced, result.Failure);
        Assert.Equal(mode, result.Mode);
        Assert.InRange(result.FrequencyOffsetHz, 22, 24);
        Assert.True(result.Decoded, result.Failure);
        Assert.Equal(HfdlFrameKind.Spdu, result.Frame!.Kind);
        Assert.Equal(octets, result.Frame.Octets);
    }

    [Theory]
    [InlineData(1200)]
    [InlineData(1800)]
    public void Equaliser_decodes_through_two_path_multipath(int bitRate)
    {
        // A second path 1.5 ms (2.7 symbols) late at 80 % of the first's amplitude: the flat channel
        // estimate cannot decode it at any SNR; the equaliser should.
        var mode = new HfdlMode(bitRate, false);
        var octets = Spdu(mode, seed: bitRate);
        var clean = HfdlBurstEncoder.Modulate(octets, mode);
        var delay = 18; // samples at 12 kHz
        var echo = Complex.FromPolarCoordinates(0.8, 1.0);
        var air = new float[clean.Length + (2 * delay)];
        for (var n = 0; n < air.Length / 2; n++)
        {
            var v = n < clean.Length / 2 ? new Complex(clean[2 * n], clean[(2 * n) + 1]) : Complex.Zero;
            if (n >= delay && n - delay < clean.Length / 2)
            {
                v += echo * new Complex(clean[2 * (n - delay)], clean[(2 * (n - delay)) + 1]);
            }

            air[2 * n] = (float)v.Real;
            air[(2 * n) + 1] = (float)v.Imaginary;
        }

        var iq = AddNoise(air, noisePower: 0.002);

        var flat = new HfdlBurstDecoder { Equalise = false }.Decode(iq, 12_000);
        var equalised = new HfdlBurstDecoder().Decode(iq, 12_000);

        Assert.False(flat.Decoded);
        Assert.True(equalised.Decoded, equalised.Failure);
        Assert.Equal(octets, equalised.Frame!.Octets);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(-400)]
    public void Follows_a_drifting_symbol_clock(double ppm)
    {
        // 400 ppm slips 1.7 symbols over a 1.8 s-interleaver burst, as seen on air; the 8PSK data
        // cannot be decoded at a fixed timing with one gain per probe block. (The equaliser's taps
        // follow a slip this clean, so it is off for the comparison.)
        var mode = new HfdlMode(1800, false);
        var octets = Spdu(mode, seed: 18);
        var clean = HfChannelSimulator.ClockOffset(HfdlBurstEncoder.Modulate(octets, mode), ppm);
        var iq = AddNoise(clean, noisePower: 0.002);

        var fixedTiming = new HfdlBurstDecoder { TrackClock = false, Equalise = false }.Decode(iq, 12_000);
        var tracked = new HfdlBurstDecoder { Equalise = false }.Decode(iq, 12_000);

        Assert.False(fixedTiming.Decoded);
        Assert.True(tracked.Decoded, tracked.Failure);
        Assert.Equal(octets, tracked.Frame!.Octets);
        Assert.InRange(tracked.ClockPpm, -ppm - 25, -ppm + 25); // a fast transmitter's symbols come early
    }

    [Fact]
    public void Leaves_a_steady_clock_alone()
    {
        var mode = new HfdlMode(1800, false);
        var octets = Spdu(mode, seed: 19);
        var iq = AddNoise(HfdlBurstEncoder.Modulate(octets, mode), noisePower: 0.002);

        var result = new HfdlBurstDecoder().Decode(iq, 12_000);

        Assert.True(result.Decoded, result.Failure);
        Assert.InRange(result.ClockPpm, -15, 15);
    }

    [Fact]
    public void Noise_is_not_a_burst()
    {
        var random = new Random(9);
        var iq = new float[12_000 * 3 * 2];
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)(0.1 * Gaussian(random));
        }

        var result = new HfdlBurstDecoder().Decode(iq, 12_000);

        Assert.False(result.Decoded);
        Assert.False(result.Synced);
    }

    // ---- Real bursts (FLEX-8400, 13276 kHz, 2026-12-08) ----

    [Theory]
    [InlineData("flex8400-13276-mpdu", HfdlFrameKind.Mpdu)]
    [InlineData("flex8400-13276-spdu", HfdlFrameKind.Spdu)]
    public void Decodes_real_bursts(string name, HfdlFrameKind kind)
    {
        var (iq, rate) = LoadBurst(name);

        var result = new HfdlBurstDecoder().Decode(iq, rate);

        Assert.True(result.Decoded, result.Failure);
        Assert.Equal(new HfdlMode(300, false), result.Mode);
        Assert.Equal(kind, result.Frame!.Kind);
        Assert.InRange(result.FrequencyOffsetHz, 20, 26);
    }

    // ---- Helpers ----

    private static (float[] Iq, double Rate) LoadBurst(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Data");
        var bytes = File.ReadAllBytes(Path.Combine(dir, name + ".cf32"));
        var iq = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, iq, 0, bytes.Length);
        using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, name + ".json")));
        return (iq, meta.RootElement.GetProperty("SampleRate").GetDouble());
    }

    /// <summary>A 64-octet SPDU with its CRC, padded with zero octets to fill the burst.</summary>
    private static byte[] Spdu(HfdlMode mode, int seed)
    {
        var random = new Random(seed);
        var body = new byte[64];
        random.NextBytes(body);
        body[0] &= 0xFE; // SPDU
        var crc = HfdlCoding.Crc16(body);
        var octets = new byte[mode.EncoderBits / 8];
        body.CopyTo(octets, 0);
        octets[64] = (byte)crc;
        octets[65] = (byte)(crc >> 8);
        return octets;
    }

    /// <summary>A complete burst (prekey, preamble, data frames) as 12 kHz channel I/Q, with offset and noise.</summary>
    private static float[] Modulate(byte[] octets, HfdlMode mode, double offsetHz, double noisePower, double rate)
    {
        Assert.Equal(12_000, rate);
        var atRate = HfdlBurstEncoder.Modulate(octets, mode);

        // 40 ms lead-in and 100 ms tail of noise, carrier offset, noise.
        var lead = (int)(0.04 * rate);
        var tail = (int)(0.1 * rate);
        var pairs = lead + (atRate.Length / 2) + tail;
        var iq = new float[pairs * 2];
        var random = new Random(42);
        var sigma = Math.Sqrt(noisePower / 2);
        for (var n = 0; n < pairs; n++)
        {
            var src = n - lead;
            var v = src >= 0 && src < atRate.Length / 2 ? new Complex(atRate[2 * src], atRate[(2 * src) + 1]) : Complex.Zero;
            v *= Complex.FromPolarCoordinates(1, 2 * Math.PI * offsetHz * n / rate);
            iq[2 * n] = (float)(v.Real + (sigma * Gaussian(random)));
            iq[(2 * n) + 1] = (float)(v.Imaginary + (sigma * Gaussian(random)));
        }

        return iq;
    }

    /// <summary>Clean 12 kHz I/Q with 40 ms of lead-in and 100 ms of tail, plus complex noise.</summary>
    private static float[] AddNoise(float[] clean, double noisePower)
    {
        var lead = 480;
        var iq = new float[clean.Length + (2 * (lead + 1200))];
        var random = new Random(7);
        var sigma = Math.Sqrt(noisePower / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            var src = i - (2 * lead);
            iq[i] = (float)((src >= 0 && src < clean.Length ? clean[src] : 0) + (sigma * Gaussian(random)));
        }

        return iq;
    }

    private static double Gaussian(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
