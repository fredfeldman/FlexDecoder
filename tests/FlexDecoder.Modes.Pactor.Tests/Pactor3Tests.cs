using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Modes.Pactor;

namespace FlexDecoder.Modes.Pactor.Tests;

public class Pactor3Tests
{
    private const double Rate = 8000;

    /// <summary>Adds noise: <paramref name="snrDb"/> is the burst power over the noise in 3 kHz.</summary>
    internal static float[] Noisy(float[] iq, double snrDb, int seed = 7)
    {
        var random = new Random(seed);
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) * (Rate / 3000) / 2);
        var y = new float[iq.Length];
        for (var i = 0; i < iq.Length; i++)
        {
            y[i] = iq[i] + (float)(sigma * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        }

        return y;
    }

    internal static List<Pactor3Burst> Receive(float[] iq, out Pactor3Receiver receiver)
    {
        receiver = new Pactor3Receiver(Rate);
        var bursts = new List<Pactor3Burst>();
        for (var i = 0; i < iq.Length; i += 2 * 800)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2 * 800, iq.Length - i)), bursts);
        }

        receiver.Flush(bursts);
        return bursts;
    }

    [Fact]
    public void Variable_headers_are_an_equidistant_code()
    {
        var codes = Pactor3Protocol.VariableHeaders;
        Assert.Equal(16, codes.Count);
        Assert.All(codes, c => Assert.Equal(16, BitOperations.PopCount(c)));
        for (var i = 0; i < codes.Count; i++)
        {
            for (var j = i + 1; j < codes.Count; j++)
            {
                Assert.Equal(16, BitOperations.PopCount(codes[i] ^ codes[j]));
            }
        }
    }

    [Fact]
    public void Tone_sets_are_symmetric_about_the_centre()
    {
        for (var level = 1; level <= 6; level++)
        {
            var set = Pactor3Protocol.ToneSets[level];
            Assert.All(set, t => Assert.Contains(17 - t, set));
            Assert.Contains(Pactor3Protocol.HeaderToneA, set);
            Assert.Contains(Pactor3Protocol.HeaderToneB, set);
        }

        Assert.Equal(-1020, Pactor3Protocol.ToneOffsetHz(0));
        Assert.Equal(1020, Pactor3Protocol.ToneOffsetHz(17));
    }

    [Fact]
    public void Every_header_layout_round_trips()
    {
        var code = Pactor3Protocol.VariableHeaders[9];
        foreach (var layout in Pactor3HeaderLayout.All)
        {
            var (a, b) = layout.Changes(code);
            double[] sa = [.. (a ?? new bool[32]).Select(c => c ? 1.0 : -1.0)];
            double[] sb = [.. (b ?? new bool[32]).Select(c => c ? 1.0 : -1.0)];
            for (var i = 0; i < 32; i++)
            {
                Assert.Equal(layout.Bit(code, i), layout.Soft(sa, sb, i) > 0);
            }
        }
    }

    [Theory]
    [InlineData(1, "DBPSK")]
    [InlineData(2, "DBPSK")]
    [InlineData(3, "DBPSK")]
    [InlineData(4, "DQPSK")]
    [InlineData(5, "DQPSK")]
    [InlineData(6, "DQPSK")]
    public void Speed_level_modulation_and_header_are_found(int level, string modulation)
    {
        var air = Pactor3Encoder.Link([level, level, level, level]);
        var bursts = Receive(Noisy(air.ToIq(Rate), 15), out var receiver);

        var packets = bursts.Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();
        Assert.Equal(4, packets.Count);
        Assert.All(packets, p =>
        {
            Assert.Equal(level, p.Level);
            Assert.Equal(modulation, p.Modulation);
            Assert.Equal(Pactor3Protocol.HeaderIndex(false, level, false), p.Header);
            Assert.True(p.HeaderAgrees);
            Assert.InRange(p.OffsetHz, -2, 2);
        });
        Assert.Equal(4, bursts.Count(b => b.Kind == Pactor3BurstKind.Control));
        Assert.Equal(Pactor3HeaderLayout.Default, receiver.Layout);
    }

    [Theory]
    [InlineData(3, 6)]
    [InlineData(4, 10)]
    [InlineData(5, 10)]
    [InlineData(6, 10)]
    public void Modulation_is_read_through_a_selective_fade(int level, double snrDb)
    {
        // Eight tones (besides the header tones) fade for half of every packet. Counted with equal
        // weight, their random phase changes outvoted the rest: these read right 2–10 times in 20.
        var right = 0;
        var total = 0;
        for (var seed = 0; seed < 3; seed++)
        {
            var r = new Random(seed);
            var air = Pactor3Encoder.Link([level, level, level, level], seed: seed + 1);
            var others = Pactor3Protocol.ToneSets[level].Where(t => t is not Pactor3Protocol.HeaderToneA and not Pactor3Protocol.HeaderToneB).ToArray();
            for (var i = 0; i < 4; i++)
            {
                var start = 0.3 + (i * Pactor3Protocol.ShortCycleSeconds);
                foreach (var tone in others.OrderBy(_ => r.Next()).Take(8))
                {
                    var from = start + 0.35 + (r.NextDouble() * 0.1);
                    air.Fade(tone, from, from + 0.5);
                }
            }

            var packets = Receive(Noisy(air.ToIq(Rate), snrDb, seed + 10), out _).Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();
            total += 4;
            right += packets.Count(p => p.Level == level && p.Modulation == (Pactor3Protocol.IsDqpsk(level) ? "DQPSK" : "DBPSK"));
        }

        Assert.True(right >= total - 1, $"{right} of {total} read right");
    }

    [Theory]
    [InlineData(60)]
    [InlineData(-85)]
    public void The_tone_grid_is_found_off_frequency(double offsetHz)
    {
        var air = Pactor3Encoder.Link([2, 3, 4, 6]);
        var packets = Receive(Noisy(air.ToIq(Rate, offsetHz), 15), out _).Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();

        Assert.Equal([2, 3, 4, 6], packets.Select(p => p.Level));
        Assert.All(packets, p => Assert.InRange(p.OffsetHz, offsetHz - 2, offsetHz + 2));
        Assert.All(packets, p => Assert.NotNull(p.Header));
    }

    [Fact]
    public void An_unknown_header_layout_is_found_and_locked()
    {
        var layout = new Pactor3HeaderLayout(Pactor3HeaderSplit.AlternateBA, true, false);
        var air = Pactor3Encoder.Link([3, 3, 3, 3, 3], requests: [2], layout: layout);
        var packets = Receive(Noisy(air.ToIq(Rate), 15), out var receiver).Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();

        Assert.Equal(layout, receiver.Layout);
        Assert.Equal([false, false, true, false, false], packets.Select(p => p.Request));
        Assert.All(packets, p => Assert.Equal(layout, p.Layout));
    }

    [Fact]
    public void Long_cycles_are_read_from_the_header()
    {
        var air = Pactor3Encoder.Link([5, 5, 5], longCycle: true);
        var packets = Receive(Noisy(air.ToIq(Rate), 15), out _).Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();

        Assert.Equal(3, packets.Count);
        Assert.All(packets, p => Assert.True(p.LongCycle));
        Assert.All(packets, p => Assert.InRange(p.Length / Rate, 3.3, 3.6));
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var bursts = Receive(Noisy(new float[2 * (int)(30 * Rate)], 0, seed: 3), out _);
        Assert.Empty(bursts);
    }

    [Fact]
    public void Pactor_i_fsk_is_not_taken_for_pactor_iii()
    {
        var iq = PactorEncoder.Fec("CQ CQ CQ de DL0PTR", 100, 2).ToIq(Rate);
        var bursts = Receive(Noisy(iq, 15), out _);
        Assert.DoesNotContain(bursts, b => b.Kind == Pactor3BurstKind.Packet);
    }

    private static List<DecodedMessage> Run(float[] iq)
    {
        var messages = new List<DecodedMessage>();
        using var decoder = new Pactor3DecoderMode().CreateDecoder(new ChannelContext(14_112_000, Rate, "test", e => messages.Add(Assert.IsType<DecodedMessage>(e))));
        var start = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < iq.Length; i += 1600)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(1600, iq.Length - i)), start + TimeSpan.FromSeconds(i / 2 / Rate));
        }

        decoder.Flush();
        return messages;
    }

    [Fact]
    public void Plug_in_reports_the_link_and_its_speed_levels()
    {
        var air = Pactor3Encoder.Link([3, 3, 4, 4, 4, 5], requests: [3]);
        var messages = Run(Noisy(air.ToIq(Rate, 25), 12));

        Assert.Equal(2, messages.Count);
        Assert.Equal("PACTOR-III link: SL3 (DBPSK)", messages[0].Summary);
        var summary = messages[1];
        Assert.Equal("PACTOR-III link: 6 packets, SL3 ×2, SL4 ×3, SL5 ×1", summary.Summary);
        var fields = summary.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("2", fields["Speed level changes"]);
        Assert.Equal("1", fields["Repeats requested"]);
        Assert.Equal("short (1.25 s)", fields["Cycle"]);
        Assert.Equal("6", fields["Control signals"]);
        Assert.Equal("6 of 6; speed level agrees with the tones in 6", fields["Headers read"]);
        Assert.StartsWith("+25", fields["Offset"]);
        Assert.Contains("SL4  DQPSK", summary.Raw);
    }

    [Fact]
    public void Plug_in_ignores_a_lone_packet()
    {
        var air = new Pactor3Air();
        Pactor3Encoder.Packet(air, 0.5, 2);
        air.End = 15;
        Assert.Empty(Run(Noisy(air.ToIq(Rate), 12)));
    }

    /// <summary>
    /// A busy FT8 channel: in every 15 s slot, transmissions from 0.5 s at random audio offsets
    /// across the channel and levels 20 dB apart, as on 7.074 MHz in the evening.
    /// </summary>
    private static float[] BusyFt8(int slots, int perSlot, int seed)
    {
        var random = new Random(seed);
        string[] texts = ["CQ K1ABC FN42", "K1ABC W9XYZ EN37", "W9XYZ K1ABC -11", "K1ABC W9XYZ R-09", "W9XYZ K1ABC RR73", "CQ DX G4ABC IO91"];
        var iq = new float[2 * (int)(slots * 15 * Rate)];
        for (var slot = 0; slot < slots; slot++)
        {
            for (var k = 0; k < perSlot; k++)
            {
                var tones = Modes.Ft8.FtxProtocol.Ft8.Tones(Modes.Ft8.Ft8Message.Pack(texts[random.Next(texts.Length)])!);
                var wave = Modes.Ft8.Ft8Waveform.Generate(tones, Rate, -1250 + (random.NextDouble() * 2450), random.NextDouble() * 6);
                var gain = (float)Math.Pow(10, -random.NextDouble());
                var at = (int)(((slot * 15) + 0.5 + (random.NextDouble() * 0.4)) * Rate);
                for (var i = 0; i < wave.Length && (2 * at) + i < iq.Length; i++)
                {
                    iq[(2 * at) + i] += gain * wave[i];
                }
            }
        }

        return iq;
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    public void A_busy_ft8_channel_is_not_taken_for_a_pactor_iii_link(int perSlot, int seed)
    {
        // As heard on 2026-12-10, 7.074 and 14.074 MHz: FT8 tones land on parts of the 120 Hz grid.
        // The receiver wants every tone of a set (and DBPSK on SL1/2); whatever still gets through
        // is neither DBPSK nor DQPSK and carries no PACTOR-III header, so the plug-in must not believe it.
        var iq = Noisy(BusyFt8(6, perSlot, seed), 25, seed);
        var packets = Receive(iq, out _).Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();
        Assert.DoesNotContain(packets, Pactor3ChannelDecoder.Credible);
        Assert.Empty(Run(iq));
    }

    [Fact]
    public void Plug_in_confirms_a_weak_link_from_its_headers()
    {
        var air = Pactor3Encoder.Link([.. Enumerable.Repeat(6, 10)], otherAmplitude: 1, seed: 1);
        var messages = Run(Noisy(air.ToIq(Rate, 17), 3, 101));
        Assert.StartsWith("PACTOR-III link: SL6", messages[0].Summary);
    }

    [Fact]
    public void Sensitivity()
    {
        var path = Environment.GetEnvironmentVariable("FD_P3_SENSITIVITY");
        if (path is null)
        {
            return;
        }

        using var w = new StreamWriter(path);
        foreach (var level in new[] { 1, 3, 6 })
        {
            foreach (var snr in new[] { 6.0, 3, 0, -3, -6 })
            {
                int packets = 0, levels = 0, headers = 0, controls = 0, credible = 0;
                for (var seed = 0; seed < 4; seed++)
                {
                    var air = Pactor3Encoder.Link([.. Enumerable.Repeat(level, 10)], otherAmplitude: 1, seed: seed);
                    var bursts = Receive(Noisy(air.ToIq(Rate, 17), snr, seed + 100), out _);
                    var p = bursts.Where(b => b.Kind == Pactor3BurstKind.Packet).ToList();
                    packets += p.Count;
                    levels += p.Count(b => b.Level == level);
                    headers += p.Count(b => b.Header == Pactor3Protocol.HeaderIndex(false, level, false));
                    credible += p.Count(b => b.Modulation != "?" || b.Header is not null);
                    controls += bursts.Count(b => b.Kind == Pactor3BurstKind.Control);
                }

                w.WriteLine($"SL{level} {snr,3} dB: packets {packets}/40, level right {levels}, header right {headers}, PSK or header {credible}, control signals {controls}/40");
            }
        }

        var noise = Receive(Noisy(new float[2 * (int)(600 * Rate)], 0, seed: 11), out _);
        w.WriteLine($"600 s of noise: {noise.Count} bursts");
    }
}
