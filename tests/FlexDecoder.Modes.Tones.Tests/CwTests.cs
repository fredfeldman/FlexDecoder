using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Tones.Cw;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Tones.Tests;

public sealed class CwTests(ITestOutputHelper output)
{
    private const double Rate = 8000;

    private const string Contact = "CQ CQ DE W1ABC W1ABC K G0XYZ DE W1ABC UR RST 579 579 NAME IS FRED QTH NEAR BOSTON WX 25 C HW CPY? <SK>";

    /// <summary>What a channel decodes from I/Q in blocks of 0.1 s.</summary>
    private static List<CwLine> Read(float[] iq)
    {
        var browser = new CwBrowser(Rate, CwDecoderMode.HalfWidthHz);
        var lines = new List<CwLine>();
        browser.LineDecoded += lines.Add;
        var samples = new Complex[iq.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = new Complex(iq[2 * i], iq[(2 * i) + 1]);
        }

        for (var i = 0; i < samples.Length; i += 800)
        {
            browser.Process(samples.AsSpan(i, Math.Min(800, samples.Length - i)));
        }

        browser.Flush();
        return lines;
    }

    /// <summary>The signal through a channel at <paramref name="hz"/>, SNR of the key-down carrier in 500 Hz.</summary>
    private static float[] Air(float[] signal, HfChannelProfile profile, double snrDb, double hz, int seed) =>
        HfChannelSimulator.Apply(signal, Rate, profile, 1, snrDb, hz, (int)(0.5 * Rate), (int)(2 * Rate), new Random(seed), 500);

    /// <summary>Characters wrong, missing or extra, as a fraction of the text sent.</summary>
    private static double ErrorRate(string sent, IEnumerable<CwLine> lines)
    {
        var got = string.Join(' ', lines.OrderBy(l => l.StartSample).Select(l => l.Text));
        var row = Enumerable.Range(0, got.Length + 1).ToArray();
        for (var i = 1; i <= sent.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= got.Length; j++)
            {
                (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (sent[i - 1] == got[j - 1] ? 0 : 1)));
            }
        }

        return (double)row[got.Length] / sent.Length;
    }

    [Theory]
    [InlineData("SOS", "... --- ...")]
    [InlineData("de w1/a <sk>", "-.. . / .-- .---- -..-. .- / ...-.-")]
    [InlineData("a~b", ".- -...")]
    public void Text_becomes_code(string text, string code) => Assert.Equal(code, Morse.Encode(text));

    [Fact]
    public void Every_code_reads_back()
    {
        foreach (var c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.,:?'-/()\"=+@")
        {
            Assert.Equal(c.ToString(), Morse.Decode(Morse.Encode(c.ToString())));
        }

        Assert.Null(Morse.Decode("..--"));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(13)]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(45)]
    public void Machine_keying_is_read_without_error_at_its_speed(double wpm)
    {
        var lines = Read(Air(CwEncoder.Encode(Contact, wpm, Rate), HfChannelProfile.Awgn, 12, -437.3, 1));

        Assert.Equal(Contact, string.Join(' ', lines.Select(l => l.Text)));
        Assert.All(lines, l =>
        {
            Assert.Equal(-437.3, l.OffsetHz, 2.0);
            Assert.InRange(l.Wpm, 0.85 * wpm, 1.15 * wpm);
            Assert.InRange(l.SnrDb, 9, 15);
        });
        Assert.InRange(lines[0].StartSample / Rate, 0.4, 0.65);
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(20, 1)]
    [InlineData(35, 4)]
    public void Weak_signals_are_copied(double wpm, double snrDb) =>
        Assert.InRange(ErrorRate(Contact, Read(Air(CwEncoder.Encode(Contact, wpm, Rate), HfChannelProfile.Awgn, snrDb, 900, 2))), 0, 0.05);

    /// <summary>Words of short letters say little by themselves; exact keying makes up for it.</summary>
    [Theory]
    [InlineData("TEST STATION TEST STATION TEST")]
    [InlineData("CQ CQ DE TEST STATION T")]
    [InlineData("THE ANTENNA IS IN THE ATTIC")]
    public void Plain_words_are_kept(string text) =>
        Assert.Equal(text, Assert.Single(Read(Air(CwEncoder.Encode(text, 20, Rate), HfChannelProfile.Awgn, 20, 0, 9))).Text);

    /// <summary>Element lengths scattered as by hand, and dashes that are not three dots.</summary>
    [Theory]
    [InlineData(13, 0.1, 3)]
    [InlineData(20, 0.15, 3.5)]
    [InlineData(20, 0.12, 2.6)]
    public void Hand_keying_is_copied(double wpm, double jitter, double dashRatio) =>
        Assert.InRange(ErrorRate(Contact, Read(Air(CwEncoder.Encode(Contact, wpm, Rate, 0, new Random(3), jitter, dashRatio), HfChannelProfile.Awgn, 15, 100, 3))), 0, 0.06);

    [Fact]
    public void Moderate_fading_is_mostly_copied()
    {
        var errors = Enumerable.Range(0, 5).Average(seed =>
            ErrorRate(Contact, Read(Air(CwEncoder.Encode(Contact, 20, Rate), HfChannelProfile.Moderate, 18, 100, 10 + seed))));
        Assert.InRange(errors, 0, 0.1);
    }

    [Fact]
    public void Signals_side_by_side_are_each_read()
    {
        (string Text, double Wpm, double Hz, double Level)[] stations =
        [
            ("CQ CQ DE K1AA K1AA K", 25, -1500, 1), ("CQ TEST DE DL2BB DL2BB", 30, -300, 0.3), ("CQ DE G3CC G3CC PSE K", 15, -240, 0.5),
            ("VVV DE F4DD/B F4DD/B", 12, 600, 0.2), ("QRL? QRL? DE JA5EE", 20, 1700, 1),
        ];
        var iq = new float[2 * (int)(30 * Rate)];
        foreach (var s in stations)
        {
            var signal = CwEncoder.Encode(s.Text, s.Wpm, Rate, s.Hz);
            for (var i = 0; i < signal.Length; i++)
            {
                iq[i + 8000] += (float)s.Level * signal[i];
            }
        }

        var lines = Read(HfChannelSimulator.Apply(iq, Rate, HfChannelProfile.Awgn, 1, 25, 0, 0, 0, new Random(4), 500));

        foreach (var s in stations)
        {
            Assert.Equal(s.Text, Assert.Single(lines, l => Math.Abs(l.OffsetHz - s.Hz) < 5).Text);
        }

        Assert.Equal(stations.Length, lines.Count);
    }

    [Fact]
    public void The_last_word_is_kept_and_the_line_ends_soon_after_it()
    {
        var iq = Air([.. CwEncoder.Encode("CQ DE W1ABC W1ABC K", 20, Rate), .. new float[2 * (int)(40 * Rate)]], HfChannelProfile.Awgn, 20, 0, 8);
        var browser = new CwBrowser(Rate, CwDecoderMode.HalfWidthHz);
        var ended = new List<(string Text, double Seconds)>();
        browser.LineDecoded += l => ended.Add((l.Text, browser.Samples / Rate));
        for (var i = 0; i < iq.Length / 2; i += 800)
        {
            browser.Process([.. Enumerable.Range(i, Math.Min(800, (iq.Length / 2) - i)).Select(k => new Complex(iq[2 * k], iq[(2 * k) + 1]))]);
        }

        var (text, seconds) = Assert.Single(ended);
        Assert.Equal("CQ DE W1ABC W1ABC K", text);
        Assert.InRange(seconds, 13, 21);
    }

    [Fact]
    public void A_second_operator_at_another_speed_is_followed()
    {
        var signal = new List<float>(CwEncoder.Encode("CQ CQ CQ DE W1ABC W1ABC W1ABC K", 28, Rate));
        signal.AddRange(new float[2 * (int)(2 * Rate)]);
        signal.AddRange(CwEncoder.Encode("W1ABC DE VK2DEF VK2DEF GM UR 599 599 IN SYDNEY HW?", 14, Rate));
        var lines = Read(Air([.. signal], HfChannelProfile.Awgn, 15, 0, 5));

        Assert.Contains("W1ABC W1ABC W1ABC", string.Join(' ', lines.Select(l => l.Text)));
        Assert.Contains("VK2DEF GM UR 599 599 IN SYDNEY HW?", string.Join(' ', lines.Select(l => l.Text)));
    }

    [Fact]
    public void Noise_carriers_and_random_keying_give_nothing()
    {
        var random = new Random(6);
        var iq = new float[2 * (int)(60 * Rate)];
        double steady = 0, keyed = 0, fsk = 0;
        var bit = false;
        for (var i = 0; i < iq.Length / 2; i++)
        {
            // A carrier, one keyed by random 30 ms bits, and 45 Bd FSK with 170 Hz shift.
            if (i % 240 == 0)
            {
                bit = random.Next(2) == 0;
            }

            var tone = (i / 176 * 7919 % 5) < 2 ? 85 : -85;
            steady += 2 * Math.PI * -1200 / Rate;
            keyed += 2 * Math.PI * 200 / Rate;
            fsk += 2 * Math.PI * (1200 + tone) / Rate;
            var noise = 0.3;
            iq[2 * i] = (float)(Math.Cos(steady) + (bit ? Math.Cos(keyed) : 0) + Math.Cos(fsk) + (noise * HfChannelSimulator.Gaussian(random)));
            iq[(2 * i) + 1] = (float)(Math.Sin(steady) + (bit ? Math.Sin(keyed) : 0) + Math.Sin(fsk) + (noise * HfChannelSimulator.Gaussian(random)));
        }

        Assert.Empty(Read(iq));
    }

    [Theory]
    [InlineData("CQ CQ DE W1ABC K", "W1ABC")]
    [InlineData("W1ABC DE DL/G0XYZ/P TNX", "DL/G0XYZ/P")]
    [InlineData("VVV DE 4U1UN", "4U1UN")]
    [InlineData("A TASTE DE LA MER", null)]
    [InlineData("CQ CQ", null)]
    public void The_sender_is_the_callsign_after_de(string text, string? sender) => Assert.Equal(sender, CwDecoderMode.Sender(text));

    [Fact]
    public void Plug_in_emits_lines_with_frequency_speed_and_sender()
    {
        var messages = new List<DecodedMessage>();
        using var decoder = new CwDecoderMode().CreateDecoder(new ChannelContext(7_030_000, Rate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                messages.Add(m);
            }
        }));
        var iq = Air(CwEncoder.Encode("CQ CQ DE W1ABC W1ABC K", 20, Rate), HfChannelProfile.Awgn, 20, 512, 7);
        for (var i = 0; i < iq.Length; i += 1600)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(1600, iq.Length - i)), DateTimeOffset.UnixEpoch);
        }

        decoder.Flush();

        var message = Assert.Single(messages);
        Assert.Equal("cw", message.ModeId);
        Assert.Equal("CQ CQ DE W1ABC W1ABC K", message.Summary);
        Assert.Equal(7_030_512, message.FrequencyHz, 3.0);
        Assert.Equal(0.5, (message.Time - DateTimeOffset.UnixEpoch).TotalSeconds, 0.1);
        Assert.Contains(new KeyValuePair<string, string>("From", "W1ABC"), message.Fields);
        Assert.Equal(1, decoder.Stats.Decoded);
    }

    /// <summary>The table for the roadmap: dotnet test --filter Category=Sweep.</summary>
    [Fact]
    [Trait("Category", "Sweep")]
    public void Sweep()
    {
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Good, HfChannelProfile.Moderate, HfChannelProfile.Poor })
        {
            foreach (var wpm in new[] { 12.0, 20, 30 })
            {
                var rates = new[] { -3.0, 0, 3, 6, 10, 15, 20 }.AsParallel().AsOrdered().Select(snr => Enumerable.Range(0, 6).Average(k =>
                    ErrorRate(Contact, Read(Air(CwEncoder.Encode(Contact, wpm, Rate), profile, snr, 100, 100 + k)))));
                output.WriteLine($"{profile.Name,-9} {wpm} WPM: {string.Join(' ', rates.Select(r => $"{r,6:P0}"))}");
            }
        }
    }
}
