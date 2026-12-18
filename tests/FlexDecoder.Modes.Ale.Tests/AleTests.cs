using FlexDecoder.Modes.Ale;

namespace FlexDecoder.Modes.Ale.Tests;

public sealed class AleTests
{
    private static readonly AleWordCodec Codec = new();

    private static int W(AlePreamble p, string text) => AleWord.Pack(p, text);

    /// <summary>
    /// Phase-continuous 8-FSK as complex I/Q: the ALE band is centred on <paramref name="centreHz"/>
    /// (0 for channel baseband). Optional Gaussian noise of the given power.
    /// </summary>
    private static float[] Modulate(IEnumerable<int> words, double rate, double centreHz = 0,
        double leadSeconds = 0.5, double noisePower = 0, int seed = 7, double amplitude = 0.5)
    {
        var symbol = (int)Math.Round(rate * AleSignal.SymbolSeconds);
        var tones = words.SelectMany(w => AleWordCodec.BitsToTones(Codec.Encode(w))).ToList();
        var lead = (int)(leadSeconds * rate);
        var total = lead + (tones.Count * symbol) + lead;
        var iq = new float[total * 2];
        double phase = 0;
        for (var t = 0; t < tones.Count; t++)
        {
            var hz = AleSignal.ToneHz(tones[t]) - AleSignal.BandCentreHz + centreHz;
            for (var s = 0; s < symbol; s++)
            {
                var n = lead + (t * symbol) + s;
                iq[2 * n] = (float)(amplitude * Math.Cos(phase));
                iq[(2 * n) + 1] = (float)(amplitude * Math.Sin(phase));
                phase += 2 * Math.PI * hz / rate;
            }
        }

        if (noisePower > 0)
        {
            var random = new Random(seed);
            var sigma = Math.Sqrt(noisePower / 2);
            for (var i = 0; i < iq.Length; i++)
            {
                var u1 = 1.0 - random.NextDouble();
                iq[i] += (float)(sigma * Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * random.NextDouble()));
            }
        }

        return iq;
    }

    private static List<AleWord> DecodeAll(float[] iq, double rate, int blockPairs = 1000)
    {
        var decoder = new AleDecoder(rate);
        var words = new List<AleWord>();
        for (var i = 0; i < iq.Length; i += blockPairs * 2)
        {
            words.AddRange(decoder.Process(iq.AsSpan(i, Math.Min(blockPairs * 2, iq.Length - i))));
        }

        words.AddRange(decoder.Flush());
        return words;
    }

    private static List<AleCall> Assemble(IEnumerable<AleWord> words, double rate)
    {
        var assembler = new AleCallAssembler(rate);
        var calls = new List<AleCall>();
        foreach (var w in words)
        {
            if (assembler.Add(w) is { } c)
            {
                calls.Add(c);
            }
        }

        if (assembler.Flush() is { } last)
        {
            calls.Add(last);
        }

        return calls;
    }

    // ---- Values from MIL-STD-188-141B Appendix A ----

    [Fact]
    public void Tones_are_gray_coded_from_750_hz()
    {
        // Fig. A-5: 750 Hz = 000, 1000 = 001, 1250 = 011, 1500 = 010, 1750 = 110, 2000 = 111, 2250 = 101, 2500 = 100.
        Assert.Equal([0b000, 0b001, 0b011, 0b010, 0b110, 0b111, 0b101, 0b100], Enumerable.Range(0, 8).Select(AleSignal.TribitOf));
        Assert.Equal(750, AleSignal.ToneHz(0));
        Assert.Equal(2500, AleSignal.ToneHz(7));
        Assert.All(Enumerable.Range(0, 8), t => Assert.Equal(t, AleSignal.ToneOf(AleSignal.TribitOf(t))));
    }

    [Fact]
    public void Golay_first_row_is_the_generator_polynomial()
    {
        var golay = new Golay24(AleSignal.GolayParityRows);

        // x^11+x^9+x^7+x^6+x^5+x+1 = 101011100011.
        Assert.Equal(0x800AE3, golay.Encode(0x800));
    }

    [Fact]
    public void Golay_corrects_three_errors_and_detects_four()
    {
        var golay = new Golay24(AleSignal.GolayParityRows);
        var random = new Random(3);
        for (var data = 0; data < 4096; data += 7)
        {
            var codeword = golay.Encode(data);
            for (var errors = 0; errors <= 4; errors++)
            {
                var received = codeword;
                var positions = Enumerable.Range(0, 24).OrderBy(_ => random.Next()).Take(errors);
                foreach (var p in positions)
                {
                    received ^= 1 << p;
                }

                var ok = golay.TryDecode(received, out var decoded, out var corrected);
                if (errors <= 3)
                {
                    Assert.True(ok);
                    Assert.Equal(data, decoded);
                    Assert.Equal(errors, corrected);
                }
                else
                {
                    Assert.False(ok);
                }
            }
        }
    }

    [Fact]
    public void Word_bits_follow_the_standard_layout()
    {
        // Word 0: A = all zeros, B = zero data with its (zero) check bits inverted to ones.
        var bits = Codec.Encode(0);

        Assert.Equal(147, bits.Length);
        for (var i = 0; i < 24; i++)
        {
            Assert.Equal(0, bits[2 * i]);                       // A1..A24
            Assert.Equal(i < 12 ? 0 : 1, bits[(2 * i) + 1]);    // B1..B12 data, B13..B24 inverted check
        }

        Assert.Equal(0, bits[48]);                              // stuff bit
        Assert.Equal(bits[..49], bits[49..98]);                 // sent three times
        Assert.Equal(bits[..49], bits[98..]);
    }

    [Fact]
    public void Preamble_is_the_first_three_bits_of_the_word()
    {
        var word = W(AlePreamble.Tis, "ABC");
        var bits = Codec.Encode(word);

        // A1 A2 A3 are interleaved at positions 0, 2, 4: TIS = 101.
        Assert.Equal([1, 0, 1], new[] { bits[0], bits[2], bits[4] });
        Assert.Equal(AlePreamble.Tis, new AleWord(word, 0, 0, 0).Preamble);
        Assert.Equal("ABC", new AleWord(word, 0, 0, 0).Text);
    }

    // ---- Codec ----

    [Fact]
    public void Codec_round_trips_and_outvotes_a_corrupted_copy()
    {
        var word = W(AlePreamble.To, "N0C");
        var bits = Codec.Encode(word);

        Assert.Equal(word, Codec.TryDecode(bits)?.Word);

        // Damage 15 bits of the middle copy: the other two still win every vote.
        for (var i = 49; i < 64; i++)
        {
            bits[i] ^= 1;
        }

        var decoded = Codec.TryDecode(bits);
        Assert.NotNull(decoded);
        Assert.Equal(word, decoded.Value.Word);
        Assert.Equal(48 - 15, decoded.Value.Unanimous);
        Assert.Equal(0, decoded.Value.Corrected);
    }

    [Fact]
    public void Codec_rejects_split_votes_unless_told_otherwise()
    {
        var word = W(AlePreamble.To, "N0C");
        var bits = Codec.Encode(word);
        for (var i = 49; i < 98; i++)
        {
            bits[i] ^= 1; // the whole middle copy disagrees
        }

        Assert.Null(Codec.TryDecode(bits));
        Assert.Equal(word, new AleWordCodec { MinUnanimous = 0 }.TryDecode(bits)?.Word);
    }

    [Fact]
    public void Codec_rejects_addresses_outside_the_basic_set()
    {
        Assert.True(AleWordCodec.IsPlausible(W(AlePreamble.To, "AB1")));
        Assert.False(AleWordCodec.IsPlausible(W(AlePreamble.To, "ab1")));
        Assert.True(AleWordCodec.IsPlausible(W(AlePreamble.Data, "HI ")));
    }

    // ---- Decoder and calls ----

    [Fact]
    public void Decodes_words_from_clean_baseband()
    {
        int[] sent = [W(AlePreamble.To, "ABC"), W(AlePreamble.To, "ABC"), W(AlePreamble.Tis, "XYZ")];

        var words = DecodeAll(Modulate(sent, 8000, leadSeconds: 0.3137), 8000);

        Assert.Equal(sent, words.Select(w => w.Bits));
        Assert.All(words, w => Assert.Equal(48, w.Unanimous));
        // Words follow each other every 392 ms.
        Assert.Equal(392, (words[1].StartSample - words[0].StartSample) / 8.0, 1);
    }

    [Fact]
    public void Decodes_through_noise()
    {
        int[] sent = [W(AlePreamble.Tis, "K1A"), W(AlePreamble.Tis, "K1A"), W(AlePreamble.Tis, "K1A")];

        // Signal power 0.25 in 8 kHz of noise power 0.05: about 7 dB SNR in the channel, ~20 dB per tone bin.
        var words = DecodeAll(Modulate(sent, 8000, noisePower: 0.05), 8000);

        Assert.Equal(sent, words.Select(w => w.Bits));
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        var iq = Modulate([], 8000, leadSeconds: 30, noisePower: 0.1);

        Assert.Empty(DecodeAll(iq, 8000));
    }

    [Fact]
    public void Assembles_a_call_with_scanning_and_long_address()
    {
        // Scanning call "TO MIS" x3, leading call with the whole address twice, conclusion TIS SAM.
        var address = new[] { W(AlePreamble.To, "MIS"), W(AlePreamble.Data, "SIS"), W(AlePreamble.Rep, "SIP"), W(AlePreamble.Data, "PI@") };
        int[] sent =
        [
            W(AlePreamble.To, "MIS"), W(AlePreamble.To, "MIS"), W(AlePreamble.To, "MIS"),
            .. address, .. address,
            W(AlePreamble.Tis, "SAM"),
        ];

        var call = Assert.Single(Assemble(DecodeAll(Modulate(sent, 8000), 8000), 8000));

        Assert.Equal("[TO] MISSISSIPPI [TIS] SAM", call.Text);
        Assert.Equal(AleCallKind.Call, call.Kind);
        Assert.Equal("SAM", call.From);
        Assert.Equal(["MISSISSIPPI"], call.To);
        Assert.True(call.AcceptingCalls);
    }

    [Fact]
    public void Assembles_soundings_and_amd_messages_as_separate_transmissions()
    {
        int[] sounding = [W(AlePreamble.Twas, "N0C"), W(AlePreamble.Data, "AL@"), W(AlePreamble.Twas, "N0C"), W(AlePreamble.Data, "AL@")];
        int[] message = [W(AlePreamble.To, "ABC"), W(AlePreamble.Cmd, "HEL"), W(AlePreamble.Data, "LO "), W(AlePreamble.Tis, "XYZ")];

        var iq = Modulate(sounding, 8000).Concat(Modulate(message, 8000)).ToArray();
        var calls = Assemble(DecodeAll(iq, 8000), 8000);

        Assert.Equal(2, calls.Count);
        Assert.Equal(AleCallKind.Sounding, calls[0].Kind);
        Assert.Equal("[TWAS] N0CAL", calls[0].Text);
        Assert.False(calls[0].AcceptingCalls);
        Assert.Equal("[TO] ABC [AMD] HELLO [TIS] XYZ", calls[1].Text);
        Assert.Equal("HELLO", calls[1].Message);
    }

    [Fact]
    public void Lqa_command_is_labelled()
    {
        // CMD 'a': W11 KA1, W12-14 MP, W15-19 SINAD 17 dB, W20-24 BER.
        var lqa = (int)AlePreamble.Cmd << 21 | 'a' << 14 | 17 << 5;
        var call = Assert.Single(Assemble(DecodeAll(Modulate([W(AlePreamble.To, "ABC"), lqa, W(AlePreamble.Tis, "XYZ")], 8000), 8000), 8000));

        Assert.Equal("[TO] ABC [CMD] LQA SINAD 17 dB [TIS] XYZ", call.Text);
    }

    [Fact]
    public void Receiver_finds_a_channel_inside_a_48_khz_stream()
    {
        const double rate = 48_000;
        const double centre = 14_100_000;
        const double dial = 14_109_000;
        int[] sent = [W(AlePreamble.Tis, "W1A"), W(AlePreamble.Tis, "W1A"), W(AlePreamble.Tis, "W1A")];

        // The ALE band sits at dial + 1625 Hz, i.e. +10.625 kHz from the stream centre.
        var iq = Modulate(sent, rate, centreHz: dial + AleSignal.BandCentreHz - centre, noisePower: 0.01);
        var receiver = new AleChannelReceiver(rate, centre, dial);
        var calls = new List<AleCall>();
        for (var i = 0; i < iq.Length; i += 9600)
        {
            calls.AddRange(receiver.Process(iq.AsSpan(i, Math.Min(9600, iq.Length - i))).Calls);
        }

        calls.AddRange(receiver.Flush().Calls);

        var call = Assert.Single(calls);
        Assert.Equal("[TIS] W1A", call.Text);
        Assert.Equal(8000, receiver.OutputRate);
    }

    // ---- Lost words and stream rates ----

    /// <summary>Replaces words <paramref name="first"/>..<paramref name="last"/> of a modulated run with noise, as a fade would.</summary>
    private static void Fade(float[] iq, double rate, double leadSeconds, int first, int last)
    {
        var wordPairs = (int)Math.Round(AleSignal.WordDuration.TotalSeconds * rate);
        var start = (int)(leadSeconds * rate) + (first * wordPairs);
        var random = new Random(11);
        for (var n = start; n < start + ((last - first + 1) * wordPairs); n++)
        {
            iq[2 * n] = (float)(0.3 * (random.NextDouble() - 0.5));
            iq[(2 * n) + 1] = (float)(0.3 * (random.NextDouble() - 0.5));
        }
    }

    private static List<AleCall> Receive(float[] iq, double rate, double centreHz, double dialHz, int blockPairs = 256)
    {
        var receiver = new AleChannelReceiver(rate, centreHz, dialHz);
        var calls = new List<AleCall>();
        for (var i = 0; i < iq.Length; i += blockPairs * 2)
        {
            calls.AddRange(receiver.Process(iq.AsSpan(i, Math.Min(blockPairs * 2, iq.Length - i))).Calls);
        }

        calls.AddRange(receiver.Flush().Calls);
        return calls;
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(3, 4)]
    public void Words_lost_to_a_fade_do_not_split_the_call(int first, int last)
    {
        int[] sent =
        [
            W(AlePreamble.To, "MIS"), W(AlePreamble.Data, "SIS"), W(AlePreamble.Rep, "SIP"), W(AlePreamble.Data, "PI@"),
            W(AlePreamble.To, "MIS"), W(AlePreamble.Data, "SIS"), W(AlePreamble.Rep, "SIP"), W(AlePreamble.Data, "PI@"),
            W(AlePreamble.Tis, "SAM"),
        ];
        var iq = Modulate(sent, 8000);
        Fade(iq, 8000, 0.5, first, last);

        // Through the receiver, so the timeout that ends a call runs between the words too.
        var call = Assert.Single(Receive(iq, 8000, 14_109_000 + AleSignal.BandCentreHz, 14_109_000));

        Assert.Equal(AleCallKind.Call, call.Kind);
        Assert.Equal("SAM", call.From);
        Assert.Equal(sent.Length - (last - first + 1), call.Words.Count);
    }

    [Fact]
    public void A_gap_off_the_word_grid_starts_a_new_transmission()
    {
        const long word = 3136; // 392 ms at 8 kHz
        var assembler = new AleCallAssembler(8000);

        Assert.Null(assembler.Add(new AleWord(W(AlePreamble.To, "ABC"), 0, 48, 0)));
        Assert.Null(assembler.Add(new AleWord(W(AlePreamble.Tis, "XYZ"), 2 * word, 48, 0)));                 // one word lost
        var first = assembler.Add(new AleWord(W(AlePreamble.Tis, "QRS"), (4 * word) + (word / 4), 48, 0));  // off the grid
        var second = assembler.Flush();

        Assert.Equal("[TO] ABC [TIS] XYZ", first?.Text);
        Assert.Equal("[TIS] QRS", second?.Text);
    }

    [Theory]
    [InlineData(24_000, 8_000)]
    [InlineData(48_000, 8_000)]
    [InlineData(96_000, 8_000)]
    [InlineData(192_000, 8_000)]
    [InlineData(2_048_000, 8_000)]
    [InlineData(250_000, 10_000)]
    [InlineData(12_000, 6_000)]
    [InlineData(16_000, 8_000)]
    public void Channel_rate_is_a_whole_number_of_khz_near_8(double input, double expected)
    {
        Assert.Equal(expected, AleChannelReceiver.ChooseChannelRate(input), 6);
    }

    [Theory]
    [InlineData(44_100)]
    [InlineData(2_400_000.5)]
    public void Rates_that_cannot_be_divided_down_are_not_supported(double input)
    {
        Assert.Throws<NotSupportedException>(() => AleChannelReceiver.ChooseChannelRate(input));
        Assert.Throws<NotSupportedException>(() => new AleChannelReceiver(input, 14_100_000, 14_109_000));
    }

    [Fact]
    public void Receiver_decodes_from_a_250_khz_stream()
    {
        const double rate = 250_000;
        const double centre = 14_100_000;
        const double dial = 14_109_000;
        int[] sent = [W(AlePreamble.Tis, "W1A"), W(AlePreamble.Tis, "W1A"), W(AlePreamble.Tis, "W1A")];

        var iq = Modulate(sent, rate, centreHz: dial + AleSignal.BandCentreHz - centre, leadSeconds: 0.2, noisePower: 0.01);

        var call = Assert.Single(Receive(iq, rate, centre, dial, blockPairs: 25_000));
        Assert.Equal("[TIS] W1A", call.Text);
    }
    // ---- Word checks and call fields ----

    [Fact]
    public void Amd_words_must_be_text_throughout_but_commands_may_carry_binary()
    {
        Assert.True(AleWordCodec.IsPlausible(W(AlePreamble.Cmd, "HEL")));
        Assert.False(AleWordCodec.IsPlausible(W(AlePreamble.Cmd, "HL")));    // control character in AMD text
        Assert.False(AleWordCodec.IsPlausible(W(AlePreamble.Cmd, "HEl")));          // lowercase is outside the 64 set
        Assert.True(AleWordCodec.IsPlausible((int)AlePreamble.Cmd << 21 | 'a' << 14 | 0x1F << 5));  // LQA command
    }

    private static AleCall AssembleWords(params int[] bits)
    {
        const long word = 3136; // 392 ms at 8 kHz
        var assembler = new AleCallAssembler(8000);
        for (var i = 0; i < bits.Length; i++)
        {
            Assert.Null(assembler.Add(new AleWord(bits[i], i * word, 48, 0)));
        }

        return assembler.Flush()!;
    }

    [Fact]
    public void From_word_gives_the_sender_when_no_tis_or_twas_is_heard()
    {
        var call = AssembleWords(W(AlePreamble.To, "ABC"), W(AlePreamble.From, "N0C"), W(AlePreamble.Data, "AL@"), W(AlePreamble.Cmd, "HI "));

        Assert.Equal(AleCallKind.Call, call.Kind);
        Assert.Equal("N0CAL", call.From);
        Assert.Null(call.AcceptingCalls);
    }

    [Fact]
    public void Tis_is_preferred_to_from_as_the_sender()
    {
        var call = AssembleWords(W(AlePreamble.To, "ABC"), W(AlePreamble.From, "N0C"), W(AlePreamble.Tis, "XYZ"));

        Assert.Equal("XYZ", call.From);
    }

    [Fact]
    public void Different_one_word_addresses_are_not_collapsed()
    {
        var call = AssembleWords(W(AlePreamble.To, "AB@"), W(AlePreamble.To, "ABC"), W(AlePreamble.Tis, "XYZ"));

        Assert.Equal("[TO] AB [TO] ABC [TIS] XYZ", call.Text);
        Assert.Equal(["AB", "ABC"], call.To);
    }

    [Fact]
    public void An_address_sent_twice_is_shown_once()
    {
        var call = AssembleWords(
            W(AlePreamble.To, "MIS"), W(AlePreamble.Data, "SIS"), W(AlePreamble.Rep, "SIP"), W(AlePreamble.Data, "PI@"),
            W(AlePreamble.To, "MIS"), W(AlePreamble.Data, "SIS"), W(AlePreamble.Rep, "SIP"), W(AlePreamble.Data, "PI@"),
            W(AlePreamble.Tis, "SAM"));

        Assert.Equal("[TO] MISSISSIPPI [TIS] SAM", call.Text);
    }

    private static (AleDecoderMode Mode, FlexDecoder.Core.Settings.JsonSettingsService Settings, string Path) PlugIn()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"fd-ale-{Guid.NewGuid():N}.json");
        var settings = new FlexDecoder.Core.Settings.JsonSettingsService(path,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FlexDecoder.Core.Settings.JsonSettingsService>.Instance);
        return (new AleDecoderMode(settings), settings, path);
    }

    [Fact]
    public void Plug_in_brings_the_scan_list_while_enabled()
    {
        var (mode, settings, path) = PlugIn();
        try
        {
            Assert.Contains(14_109_000, mode.AutoChannelFrequencies);
            Assert.Equal(mode.AutoChannelFrequencies.Order(), mode.AutoChannelFrequencies);

            settings.Current.Ale.Enabled = false;
            Assert.Empty(mode.AutoChannelFrequencies);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Plug_in_reports_a_call_timed_from_the_runs_first_sample()
    {
        var (mode, _, path) = PlugIn();
        try
        {
            int[] sent = [W(AlePreamble.To, "ABC"), W(AlePreamble.To, "ABC"), W(AlePreamble.Tis, "XYZ"), W(AlePreamble.Tis, "XYZ")];
            var iq = Modulate(sent, 8000, leadSeconds: 1.25, noisePower: 0.01);
            var messages = new List<FlexDecoder.Core.Decoding.DecodedMessage>();
            using var decoder = mode.CreateDecoder(new FlexDecoder.Core.Decoding.ChannelContext(14_109_000, 8000, "test",
                e => messages.Add(Assert.IsType<FlexDecoder.Core.Decoding.DecodedMessage>(e))));

            // A run of noise, flushed, then the call 1.25 s into a second run.
            var first = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
            decoder.Process(Modulate([], 8000, leadSeconds: 1, noisePower: 0.01), first);
            decoder.Flush();
            var second = first.AddMinutes(3);
            for (var i = 0; i < iq.Length; i += 512)
            {
                decoder.Process(iq.AsSpan(i, Math.Min(512, iq.Length - i)), second + TimeSpan.FromSeconds(i / 2 / 8000.0));
            }

            decoder.Flush();

            var m = Assert.Single(messages);
            Assert.Equal("ale", m.ModeId);
            Assert.Equal("Call XYZ → ABC", m.Summary);
            Assert.Equal(14_109_000, m.FrequencyHz);
            Assert.Equal(1.25, (m.Time - second).TotalSeconds, 0.02);
            Assert.Contains(m.Fields, f => f.Key == "From" && f.Value == "XYZ");
            Assert.Equal(1, decoder.Stats.Decoded);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Plug_in_refuses_a_channel_rate_the_decoder_cannot_use()
    {
        var (mode, _, path) = PlugIn();
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                mode.CreateDecoder(new FlexDecoder.Core.Decoding.ChannelContext(14_109_000, 7350, "test", _ => { })));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
