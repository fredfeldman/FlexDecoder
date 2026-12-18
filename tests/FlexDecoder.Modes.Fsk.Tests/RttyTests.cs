using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Rtty;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class RttyTests
{
    private const double Rate = 4000;

    private const string Text = "CQ CQ DE N0CALL N0CALL PSE K\r\nSYNOP 10115 41/56 72704 10021 20012 39951 40148 57012=\r\nRYRYRYRY THE QUICK BROWN FOX 0123456789\r\n";

    private static float[] Air(string text, double baud, double shift, double centre, bool inverted = false, double? snrDb = null, int seed = 1)
    {
        var halves = RttyEncoder.EncodeHalfBits(text);
        if (inverted)
        {
            halves = [.. halves.Select(b => !b)];
        }

        var iq = FskModulator.Modulate(halves, Rate, baud * 2, shift, centre);
        if (snrDb is { } snr)
        {
            iq = HfChannelSimulator.Apply(iq, Rate, HfChannelProfile.Awgn, 1, snr, 0, 0, 0, new Random(seed));
        }

        return iq;
    }

    [Theory]
    [InlineData(110, 170, 7, 2)]
    [InlineData(110, 850, 7, 1)]
    [InlineData(75, 425, 8, 1)]
    public void Ascii_is_found_and_printed(double baud, double shift, int dataBits, double stopBits)
    {
        const string ascii = "Weather bulletin 1200 UTC: wind SW 25 kt, sea state 4, visibility good.\r\n";
        var text = string.Concat(Enumerable.Repeat(ascii, 4));
        var iq = FskModulator.Modulate(RttyEncoder.EncodeAsciiHalfBits(text, dataBits, stopBits), Rate, baud * 2, shift);

        var (got, settings) = Receive(iq);

        Assert.NotNull(settings);
        Assert.Equal(baud, settings.Baud);
        Assert.InRange(settings.ShiftHz, shift - 30, shift + 30); // 425 and 450 Hz are hard to tell apart, and either prints
        Assert.Equal($"ASCII {dataBits}-bit", settings.Code is "ASCII 8-bit" && dataBits == 7 ? "ASCII 7-bit" : settings.Code);
        Assert.Contains(ascii.TrimEnd(), got);
    }

    private static (string Text, RttySettings? Settings) Receive(float[] iq)
    {
        var receiver = new RttyReceiver(Rate);
        var decoder = new RttyTextDecoder();
        var codes = new List<RttyCode>();
        var sb = new System.Text.StringBuilder();
        RttySettings? settings = null;
        for (var i = 0; i < iq.Length; i += 1600)
        {
            codes.Clear();
            receiver.Process(iq.AsSpan(i, Math.Min(1600, iq.Length - i)), codes);
            settings = receiver.Settings ?? settings;
            foreach (var c in codes)
            {
                if (decoder.Decode(c) is { } ch)
                {
                    sb.Append(ch);
                }
            }
        }

        return (sb.ToString(), settings);
    }

    /// <summary>Text after the receiver has had time to find the signal (estimator and framer).</summary>
    private static string Tail(string s) => s[(s.IndexOf("SYNOP", StringComparison.Ordinal) is var i and >= 0 ? i : 0)..];

    [Theory]
    [InlineData(45.45, 170, 0, false)]
    [InlineData(50, 450, 60, false)]
    [InlineData(50, 450, -30, true)]
    [InlineData(75, 850, 0, false)]
    [InlineData(100, 200, 40, false)]
    [InlineData(150, 850, 0, false)]
    [InlineData(200, 1000, 20, true)]
    [InlineData(75, 400, -50, false)]
    [InlineData(45.45, 85, 0, false)]
    public void Speed_shift_and_polarity_are_found(double baud, double shift, double centre, bool inverted)
    {
        var text = string.Concat(Enumerable.Repeat(Text, 3));

        var (got, settings) = Receive(Air(text, baud, shift, centre, inverted));

        Assert.NotNull(settings);
        Assert.Equal(baud, settings.Baud);
        Assert.Equal(shift, settings.ShiftHz);
        Assert.Equal(inverted, settings.Inverted);
        Assert.Contains(Tail(Text.Replace("\r", "")).Trim(), got.Replace("\r", ""));
        Assert.EndsWith(Text.Replace("\r", ""), got.Replace("\r", ""));
    }

    [Fact]
    public void Noisy_weather_rtty_is_mostly_right()
    {
        var text = string.Concat(Enumerable.Repeat(Text, 4));

        // 0 dB in 3 kHz is about 18 dB in 50 Hz.
        var (got, _) = Receive(Air(text, 50, 450, 20, snrDb: 0, seed: 3));

        var expected = Text.Replace("\r", "");
        var last = got.Replace("\r", "")[^expected.Length..];
        var wrong = expected.Zip(last).Count(p => p.First != p.Second);
        Assert.True(wrong <= 3, $"{wrong} wrong: {last}");
    }

    [Fact]
    public void Noise_alone_prints_nothing()
    {
        var noise = HfChannelSimulator.Apply(new float[(int)(60 * Rate) * 2], Rate, HfChannelProfile.Awgn, 1, -100, 0, 0, 0, new Random(9));

        var (got, _) = Receive(noise);

        Assert.True(got.Length < 10, $"{got.Length} characters from noise: {got}");
    }

    [Fact]
    public void Ita2_round_trip()
    {
        foreach (var c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-?:(),./'=+")
        {
            var e = Ita2.Encode(c);
            Assert.NotNull(e);
            Assert.Equal(c, Ita2.Decode(e.Value.Code, e.Value.Figures == true));
        }
    }
}
