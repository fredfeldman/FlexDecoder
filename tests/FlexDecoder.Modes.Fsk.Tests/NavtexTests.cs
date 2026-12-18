using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Fsk.Navtex;
using FlexDecoder.Modes.Fsk.Sitor;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class NavtexTests
{
    internal const double Rate = 2000;

    internal const string Body = "GALE WARNING NR 042\r\nAT 081200 UTC LOW 998 HPA 52N 015W MOVING EAST 25 KTS.\r\nWINDS SW 8 TO SEV GALE 9.";

    internal static float[] Air(bool[] bits, double centreHz = 0, double? snrDb = null, int seed = 1, double leadSeconds = 0.3)
    {
        var lead = new float[(int)(leadSeconds * Rate) * 2];
        var iq = lead.Concat(FskModulator.Modulate(bits, Rate, 100, 170, centreHz)).Concat(lead).ToArray();
        if (snrDb is { } snr)
        {
            var power = HfChannelSimulator.MeanPower(FskModulator.Modulate(bits.Take(100), Rate, 100, 170));
            iq = HfChannelSimulator.Apply(iq, Rate, HfChannelProfile.Awgn, power, snr, 0, 0, 0, new Random(seed));
        }

        return iq;
    }

    internal static (string Text, List<NavtexMessage> Messages, int Errors) Receive(float[] iq, int block = 400)
    {
        var receiver = new SyncFskReceiver(Rate);
        var sitor = new SitorBReceiver();
        var text = new SitorTextDecoder();
        var assembler = new NavtexAssembler();
        var symbols = new List<FskSymbol>();
        var chars = new List<SitorCharacter>();
        var output = new System.Text.StringBuilder();
        var messages = new List<NavtexMessage>();
        var errors = 0;
        var t0 = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < iq.Length; i += block * 2)
        {
            symbols.Clear();
            chars.Clear();
            receiver.Process(iq.AsSpan(i, Math.Min(block * 2, iq.Length - i)), symbols);
            sitor.Add(symbols, chars);
            foreach (var c in chars)
            {
                errors += c.Error ? 1 : 0;
                if (text.Decode(c) is { } ch)
                {
                    output.Append(ch);
                    if (assembler.Add(ch, t0.AddSeconds(c.Sample / Rate)) is { } m)
                    {
                        messages.Add(m);
                    }
                }
            }
        }

        if (assembler.Lost() is { } last)
        {
            messages.Add(last);
        }

        return (output.ToString(), messages, errors);
    }

    [Fact]
    public void Code_table_has_35_four_bit_codes()
    {
        Assert.Equal(35, Ccir476.Codes.Count);
        Assert.All(Ccir476.Codes, c => Assert.True(Ccir476.IsValid(c)));
        Assert.Equal('A', Ccir476.Decode(0x47, false));
        Assert.Equal('-', Ccir476.Decode(0x47, true));
        Assert.Equal('T', Ccir476.Decode(0x74, false));
    }

    [Fact]
    public void Clean_message_is_received_whole()
    {
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'B', 42, Body));

        var (_, messages, errors) = Receive(Air(bits));

        var m = Assert.Single(messages);
        Assert.Equal("SB42", m.Id);
        Assert.Equal(Body.Replace("\r", ""), m.Text);
        Assert.True(m.Complete);
        Assert.Equal(0, m.Errors);
        Assert.Equal(0, errors);
        Assert.Equal("Meteorological warning", m.SubjectName);
    }

    [Theory]
    [InlineData(55.0, 1)]
    [InlineData(-80.0, 1)]
    [InlineData(0.0, -1)]
    public void Off_frequency_or_inverted_signals_are_received(double centreHz, int polarity)
    {
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('E', 'A', 7, Body), phasingPairs: 80);
        if (polarity < 0)
        {
            bits = [.. bits.Select(b => !b)];
        }

        var (_, messages, _) = Receive(Air(bits, centreHz));

        var m = Assert.Single(messages);
        Assert.Equal("EA07", m.Id);
        Assert.Equal(Body.Replace("\r", ""), m.Text);
    }

    [Fact]
    public void Time_diversity_recovers_characters_lost_in_one_copy()
    {
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('K', 'E', 1, Body));

        // Damage one copy of many characters: every 9th slot after phasing gets a bit flipped,
        // which breaks its four-ones rule.
        for (var slot = 90; slot * 7 + 7 < bits.Length; slot += 9)
        {
            bits[(slot * 7) + (slot % 7)] = !bits[(slot * 7) + (slot % 7)];
        }

        var (_, messages, errors) = Receive(Air(bits));

        var m = Assert.Single(messages);
        Assert.Equal(Body.Replace("\r", ""), m.Text);
        Assert.Equal(0, errors);
    }

    [Fact]
    public void Noisy_message_comes_through_with_few_errors()
    {
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'A', 99, Body));

        // 0 dB in 3 kHz is about 15 dB in the 100 Hz symbol bandwidth.
        var (_, messages, _) = Receive(Air(bits, 23, snrDb: 0, seed: 4));

        var m = Assert.Single(messages);
        Assert.Equal("SA99", m.Id);
        Assert.True(m.CharacterErrorRate < 0.02, $"CER {m.CharacterErrorRate:P1}");
    }

    [Fact]
    public void Noise_alone_gives_no_message_and_little_text()
    {
        var noise = HfChannelSimulator.Apply(new float[(int)(60 * Rate) * 2], Rate, HfChannelProfile.Awgn, 1, -100, 0, 0, 0, new Random(5));

        var (text, messages, _) = Receive(noise);

        Assert.Empty(messages);
        Assert.True(text.Length < 30, $"{text.Length} characters from noise: {text}");
    }

    [Fact]
    public void Message_cut_off_is_reported_incomplete()
    {
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'B', 42, Body));
        var cut = bits[..(bits.Length * 2 / 3)];

        var (_, messages, _) = Receive(Air(cut));

        var m = Assert.Single(messages);
        Assert.False(m.Complete);
        Assert.StartsWith("GALE WARNING", m.Text);
    }

    [Fact]
    public void Message_with_a_broken_header_is_kept_as_unknown()
    {
        var assembler = new NavtexAssembler();
        var start = DateTimeOffset.UnixEpoch;
        NavtexMessage? done = null;
        var i = 0;
        foreach (var c in "RYRY ZCZC**E7\nGALE WARNING NR 042\nWINDS SW 8.\nNNNN\n")
        {
            done ??= assembler.Add(c, start + TimeSpan.FromSeconds(i++));
        }

        Assert.NotNull(done);
        Assert.Equal("??00", done.Id);
        Assert.Equal("GALE WARNING NR 042\nWINDS SW 8.", done.Text);
        Assert.Equal(start + TimeSpan.FromSeconds(5), done.Time);
        Assert.True(done.Complete);
    }
}
