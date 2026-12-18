using System.Numerics;
using FlexDecoder.Modes.Wspr;

namespace FlexDecoder.Modes.Wspr.Tests;

public class CodecTests
{
    [Theory]
    [InlineData("K1ABC", "FN42", 37)]
    [InlineData("G4JNT", "IO90", 30)]
    [InlineData("GD4JNT", "IO74", 0)]
    [InlineData("VK2BJX", "QF56", 60)]
    [InlineData("W1AW", "FN31", 23)]
    public void Messages_round_trip(string call, string locator, int power)
    {
        var m = new WsprMessage(call, locator, power);
        var bits = WsprCodec.Pack(m)!;
        Assert.Equal(50, bits.Length);
        Assert.Equal(m, WsprCodec.Unpack(bits));
    }

    [Fact]
    public void Callsigns_follow_the_specification()
    {
        // "G4JNT" becomes "[sp]G4JNT"; the specification's maximum N is 262177560.
        Assert.Equal(WsprCodec.PackCallsign(" G4JNT"), WsprCodec.PackCallsign("G4JNT"));
        Assert.True(WsprCodec.PackCallsign("ZZ9ZZZ") < 262_177_560);
        Assert.Null(WsprCodec.PackCallsign("ABCDEF"));     // no digit third
        Assert.Null(WsprCodec.PackCallsign("G4JN1"));      // digit after the area digit
    }

    [Fact]
    public void Locators_span_the_specification_range()
    {
        Assert.Equal(32220, WsprCodec.PackLocator("AA00"));
        Assert.Equal(179, WsprCodec.PackLocator("RR99"));
        Assert.Null(WsprCodec.PackLocator("SA00"));
    }

    [Fact]
    public void Interleaver_is_a_permutation_by_bit_reversal()
    {
        Assert.Equal(162, WsprCodec.Interleave.Distinct().Count());
        Assert.All(WsprCodec.Interleave, j => Assert.InRange(j, 0, 161));
        Assert.Equal(0, WsprCodec.Interleave[0]);
        Assert.Equal(128, WsprCodec.Interleave[1]);     // the specification's example: 1 → 128
        Assert.Equal(64, WsprCodec.Interleave[2]);
    }

    [Fact]
    public void Sync_vector_has_162_bits()
    {
        Assert.Equal(162, WsprCodec.Sync.Length);
        Assert.Equal([1, 1, 0, 0, 0, 0, 0, 0, 1, 0], WsprCodec.Sync[..10]);
    }

    [Fact]
    public void Symbols_carry_sync_in_the_low_bit()
    {
        var tones = WsprCodec.Tones(new WsprMessage("K1ABC", "FN42", 37))!;
        Assert.Equal(162, tones.Length);
        for (var i = 0; i < 162; i++)
        {
            Assert.Equal(WsprCodec.Sync[i], tones[i] & 1);
        }
    }

    [Fact]
    public void Odd_powers_are_not_standard_messages()
    {
        var bits = WsprCodec.Pack(new WsprMessage("K1ABC", "FN42", 35))!;
        Assert.Null(WsprCodec.Unpack(bits));
    }

    [Fact]
    public void Fano_decodes_clean_and_noisy_code()
    {
        var random = new Random(1);
        var m = new WsprMessage("K1ABC", "FN42", 37);
        var code = WsprCodec.Encode(WsprCodec.Pack(m)!);

        // Antipodal ±1 with noise σ = 0.8 (Eb/N0 ≈ 4.9 dB at rate ½): LLR = 2y/σ².
        var llr = code.Select(b => (b == 1 ? 1.0 : -1.0) + (0.8 * Gaussian(random))).Select(y => 2 * y / 0.64).ToArray();
        var result = FanoDecoder.Decode(llr);
        Assert.NotNull(result);
        Assert.Equal(m, WsprCodec.Unpack(result.Value.Bits));
    }

    internal static double Gaussian(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}

public class DecoderTests
{
    internal const double Rate = WsprDecoder.Rate;

    /// <summary>A 117 s window at 375 Hz: signals start 3 s in (nominal), noise for a 2500 Hz SNR.</summary>
    internal static Complex[] Window(Random random, params (WsprMessage Message, double CentreHz, double SnrDb, double DtSeconds, double DriftHzPerMinute)[] signals)
    {
        var n = (int)(117 * Rate);
        var x = new Complex[n];

        // Unit-power noise; a signal of SNR s in 2500 Hz has power 10^(s/10) · 2500 / 375.
        for (var i = 0; i < n; i++)
        {
            x[i] = new Complex(CodecTests.Gaussian(random), CodecTests.Gaussian(random)) / Math.Sqrt(2);
        }

        foreach (var s in signals)
        {
            var amplitude = Math.Sqrt(Math.Pow(10, s.SnrDb / 10) * 2500 / Rate);
            var tones = WsprCodec.Tones(s.Message)!;
            var iq = WsprWaveform.Generate(tones, Rate, s.CentreHz - (1.5 * WsprCodec.ToneSpacingHz), random.NextDouble() * 6, s.DriftHzPerMinute);
            var start = (int)Math.Round((3 + s.DtSeconds) * Rate);
            for (var i = 0; i < iq.Length / 2 && start + i < n; i++)
            {
                x[start + i] += amplitude * new Complex(iq[2 * i], iq[(2 * i) + 1]);
            }
        }

        return x;
    }

    [Fact]
    public void Decodes_a_clean_signal_with_its_frequency_time_and_snr()
    {
        var m = new WsprMessage("K1ABC", "FN42", 37);
        var results = new WsprDecoder(Rate).Decode(Window(new Random(2), (m, 23.4, -15, 0.4, 0)));
        var d = Assert.Single(results);
        Assert.Equal(m, d.Message);
        Assert.InRange(d.FrequencyHz, 23.2, 23.6);
        Assert.InRange(d.StartSeconds, 3.3, 3.5);
        Assert.InRange(d.SnrDb, -17, -13);
        Assert.InRange(d.DriftHzPerMinute, -0.3, 0.3);
    }

    [Fact]
    public void Follows_drift()
    {
        var m = new WsprMessage("G4JNT", "IO90", 30);
        var d = Assert.Single(new WsprDecoder(Rate).Decode(Window(new Random(3), (m, -40, -20, 0, 1.0))));
        Assert.Equal(m, d.Message);
        Assert.InRange(d.DriftHzPerMinute, 0.7, 1.3);
    }

    [Fact]
    public void Decodes_several_signals_in_the_segment()
    {
        (WsprMessage, double, double, double, double)[] signals =
        [
            (new("K1ABC", "FN42", 37), -90, -18, 0.2, 0),
            (new("G4JNT", "IO90", 30), -45, -22, -0.5, 0.3),
            (new("VK2BJX", "QF56", 40), 5, -20, 1.0, 0),
            (new("W1AW", "FN31", 23), 52, -16, 0, -0.5),
            (new("JA1XYZ", "PM95", 33), 95, -24, 0.6, 0),
        ];
        var results = new WsprDecoder(Rate).Decode(Window(new Random(4), signals));
        Assert.Equal(signals.Select(s => s.Item1).OrderBy(m => m.Callsign), results.Select(r => r.Message).OrderBy(m => m.Callsign));
    }

    [Theory]
    [InlineData(-26, 9)]
    [InlineData(-27, 7)]
    public void Decodes_weak_signals(double snr, int atLeast)
    {
        var decoder = new WsprDecoder(Rate);
        var random = new Random((int)(snr * 10));
        var decoded = 0;
        for (var i = 0; i < 10; i++)
        {
            var m = new WsprMessage("K1ABC", "FN42", 37);
            var results = decoder.Decode(Window(random, (m, (random.NextDouble() * 160) - 80, snr, (random.NextDouble() * 2) - 1, 0)));
            decoded += results.Count(r => r.Message == m);
        }

        Assert.True(decoded >= atLeast, $"{decoded}/10 decoded at {snr} dB");
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        var decoder = new WsprDecoder(Rate);
        var random = new Random(5);
        for (var i = 0; i < 5; i++)
        {
            Assert.Empty(decoder.Decode(Window(random)));
        }
    }

    [Fact]
    public void LnI0_matches_the_series()
    {
        // I0(x) = Σ (x/2)^2k / (k!)²
        foreach (var x in new[] { 0.0, 0.5, 2.0, 3.7, 3.8, 10.0, 40.0 })
        {
            double sum = 0, term = 1;
            for (var k = 0; k < 200; k++)
            {
                if (k > 0)
                {
                    term *= x * x / 4 / (k * k);
                }

                sum += term;
            }

            Assert.Equal(Math.Log(sum), WsprDecoder.LnI0(x), 4);
        }
    }
}

public class ChannelTests
{
    [Fact]
    public void The_channel_decodes_two_minute_slots_with_time_error_and_fields()
    {
        // Wait for the background slot decode however long a loaded machine takes.
        var mode = new WsprDecoderMode(null!, null!) { FlushWait = Timeout.InfiniteTimeSpan };
        Assert.Equal("wspr", mode.Id);
        var events = new List<FlexDecoder.Core.Decoding.DecodeEvent>();
        var context = new FlexDecoder.Core.Decoding.ChannelContext(14_095_600, WsprDecoder.Rate, "test", e => { lock (events) { events.Add(e); } });
        using var decoder = mode.CreateDecoder(context);

        // From 11:59:30 UTC; the transmission starts 0.3 s late in the 12:00 slot, 1540 Hz above the dial.
        const double rate = WsprDecoder.Rate;
        var origin = new DateTimeOffset(2026, 12, 9, 11, 59, 30, TimeSpan.Zero);
        var slot = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var random = new Random(7);
        var x = new Complex[(int)(150 * rate)];
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = new Complex(CodecTests.Gaussian(random), CodecTests.Gaussian(random)) / Math.Sqrt(2);
        }

        var m = new WsprMessage("K1ABC", "FN42", 37);
        var iq = WsprWaveform.Generate(WsprCodec.Tones(m)!, rate, 40 - (1.5 * WsprCodec.ToneSpacingHz));
        var start = (int)Math.Round(31.3 * rate);
        var amplitude = Math.Sqrt(Math.Pow(10, -20 / 10.0) * 2500 / rate);
        for (var i = 0; i < iq.Length / 2; i++)
        {
            x[start + i] += amplitude * new Complex(iq[2 * i], iq[(2 * i) + 1]);
        }

        const int block = 375;
        var buffer = new float[2 * block];
        for (var i = 0; i + block <= x.Length; i += block)
        {
            for (var k = 0; k < block; k++)
            {
                buffer[2 * k] = (float)x[i + k].Real;
                buffer[(2 * k) + 1] = (float)x[i + k].Imaginary;
            }

            decoder.Process(buffer, origin + TimeSpan.FromSeconds(i / rate));
        }

        decoder.Flush();
        var message = Assert.Single(events.OfType<FlexDecoder.Core.Decoding.DecodedMessage>());
        Assert.Equal("wspr", message.ModeId);
        Assert.Equal("K1ABC FN42 37", message.Summary);
        Assert.Equal(slot, message.Time);
        Assert.InRange(message.FrequencyHz, 14_097_140 - 0.3, 14_097_140 + 0.3);
        Assert.Equal("+0.3 s", message.Fields.Single(f => f.Key == "DT").Value);
        Assert.Equal("FN42", message.Fields.Single(f => f.Key == "Locator").Value);
        Assert.Equal("37 dBm", message.Fields.Single(f => f.Key == "Power").Value);
    }
}
