using System.Text;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Pactor.Tests;

public sealed class DecoderTests
{
    public const double Rate = 2000;
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private const string Bulletin = "QST de DL0PTR: PACTOR-I bulletin test 73.\r\nSecond line, 0123456789.\r\n";
    private const string MasterText = "Good morning, this is the master station with a short message.\r\n";
    private const string SlaveText = "Roger, slave here.\r\n";

    /// <summary>The air signal with white noise of <paramref name="noise"/> RMS per component, offset in frequency.</summary>
    public static float[] Air(PactorAir air, double noise = 0, double offsetHz = 0, int seed = 1)
    {
        var iq = air.ToIq(Rate);
        var random = new Random(seed);
        for (var n = 0; n < iq.Length / 2; n++)
        {
            var p = 2 * Math.PI * offsetHz * n / Rate;
            var (i, q) = (iq[2 * n], iq[(2 * n) + 1]);
            iq[2 * n] = (float)((i * Math.Cos(p)) - (q * Math.Sin(p)) + (noise * Gaussian(random)));
            iq[(2 * n) + 1] = (float)((i * Math.Sin(p)) + (q * Math.Cos(p)) + (noise * Gaussian(random)));
        }

        return iq;
    }

    private static double Gaussian(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    public static List<PactorEvent> Receive(float[] iq, out PactorReceiver receiver)
    {
        receiver = new PactorReceiver(Rate);
        var events = new List<PactorEvent>();
        for (var i = 0; i < iq.Length; i += 1000)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(1000, iq.Length - i)), events);
        }

        receiver.Flush(events);
        return events;
    }

    public static List<DecodedMessage> Run(float[] iq, double hz = 14_105_000)
    {
        var messages = new List<DecodedMessage>();
        using var decoder = new PactorDecoderMode().CreateDecoder(new ChannelContext(hz, Rate, "test", e => messages.Add(Assert.IsType<DecodedMessage>(e))));
        for (var i = 0; i < iq.Length; i += 1000)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(1000, iq.Length - i)), Start + TimeSpan.FromSeconds(i / 2 / Rate));
        }

        decoder.Flush();
        return messages;
    }

    private static string TextOf(IEnumerable<PactorFrame> frames)
    {
        var sb = new StringBuilder();
        PactorFrame? last = null;
        foreach (var f in frames)
        {
            if (last is null || last.Header != f.Header)
            {
                sb.Append(f.Text);
            }

            last = f;
        }

        return sb.ToString();
    }

    [Theory]
    [InlineData(100, PactorDataFormat.Huffman)]
    [InlineData(200, PactorDataFormat.Huffman)]
    [InlineData(100, PactorDataFormat.Ascii)]
    [InlineData(200, PactorDataFormat.Ascii)]
    public void Fec_transmission_is_read_at_either_speed_and_format(int baud, PactorDataFormat format)
    {
        var events = Receive(Air(PactorEncoder.Fec(Bulletin, baud, 2, format)), out _);

        var frames = events.OfType<PactorFrame>().ToList();
        Assert.All(frames, f => Assert.Equal(baud, f.Baud));
        Assert.All(frames, f => Assert.Equal(format, f.Status.Format));
        Assert.Equal(Bulletin, TextOf(frames));

        // Each packet twice, polarity alternating, header toggling with each new packet.
        Assert.Equal(frames.Count / 2 * 2, frames.Count);
        Assert.Contains(frames, f => f.Inverted);
        Assert.Contains(frames, f => !f.Inverted);
        Assert.Equal(0xAA, frames[0].Header);
        Assert.Equal(1, frames[0].Status.Count);
    }

    [Fact]
    public void Arq_link_is_read_from_both_stations_with_call_control_signals_and_qrt()
    {
        var air = PactorEncoder.ArqExchange("DL0ABC", MasterText, SlaveText, slaveHz: 15);
        var events = Receive(Air(air, noise: 0.05), out var receiver);

        var call = Assert.IsType<PactorCall>(events.First());
        Assert.Equal("DL0ABC", call.Callsign);
        Assert.True(call.FastCopyMatches);
        Assert.False(call.Reversed);

        var frames = events.OfType<PactorFrame>().ToList();
        Assert.All(frames.SkipLast(1), f => Assert.Equal(200, f.Baud));
        Assert.True(frames[^1].Status.Qrt);
        Assert.Equal(PactorCrc.Default, receiver.Crc);

        var controls = events.OfType<PactorControl>().Select(c => c.Index).ToList();
        Assert.Equal(3, controls[0]); // CS4 after the call: go to 200 Bd
        Assert.Contains(0, controls); // CS1 acknowledgements
        Assert.Contains(2, controls); // CS3 changeovers
    }

    [Fact]
    public void Plug_in_reports_call_lines_per_station_qrt_and_link_summary()
    {
        var air = PactorEncoder.ArqExchange("DL0ABC", MasterText, SlaveText, lostPackets: [1], slaveHz: -20);
        var messages = Run(Air(air, noise: 0.05));

        Assert.Equal("Call to DL0ABC", messages[0].Summary);
        var lines = messages.Where(m => m.Fields.Any(f => f.Key == "Speed")).ToList();
        Assert.Equal(MasterText.TrimEnd(), Assert.Single(lines, l => l.Summary.StartsWith("A:", StringComparison.Ordinal)).Raw);
        var slave = Assert.Single(lines, l => l.Summary.StartsWith("B:", StringComparison.Ordinal));
        Assert.Equal(SlaveText.TrimEnd(), slave.Raw);
        Assert.Equal("DL0ABC", slave.Fields.First(f => f.Key == "Station").Value);
        Assert.Equal("200 Bd", slave.Fields.First(f => f.Key == "Speed").Value);

        var qrt = Assert.Single(messages, m => m.Summary.StartsWith("QRT", StringComparison.Ordinal));
        Assert.Equal("QRT to DL0ABC", qrt.Summary);

        var link = messages[^1];
        Assert.StartsWith("PACTOR-I link:", link.Summary);
        Assert.Equal("QRT", link.Fields.First(f => f.Key == "Ended").Value);
        Assert.Contains("(1 repeats)", link.Fields.First(f => f.Key == "Packets").Value);
        Assert.Contains("CS1", link.Fields.First(f => f.Key == "Control signals").Value);
        Assert.Contains("repeat", link.Raw);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(15)]
    public void Any_crc_variant_is_found_and_locked(int which)
    {
        var crc = PactorCrc.All[which];
        var events = Receive(Air(PactorEncoder.Fec(Bulletin + Bulletin, 200, 2, crc: crc)), out var receiver);

        Assert.Equal(crc, receiver.Crc);
        Assert.Equal(Bulletin + Bulletin, TextOf(events.OfType<PactorFrame>()));
    }

    [Theory]
    [InlineData(60)]
    [InlineData(-90)]
    public void Afc_follows_a_signal_off_the_channel_centre(double offsetHz)
    {
        var text = string.Concat(Enumerable.Repeat(Bulletin, 3));
        var events = Receive(Air(PactorEncoder.Fec(text, 100, 2), noise: 0.1, offsetHz: offsetHz), out var receiver);

        Assert.InRange(receiver.CentreHz, offsetHz - 10, offsetHz + 10);
        Assert.EndsWith(Bulletin, TextOf(events.OfType<PactorFrame>()));
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var iq = new float[(int)(120 * Rate) * 2];
        var random = new Random(9);
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)Gaussian(random);
        }

        Assert.DoesNotContain(Receive(iq, out _), e => e is not PactorControl);
        Assert.Empty(Run(iq));
    }

    [Fact]
    public void Memory_arq_invents_no_copies_after_a_transmission_ends()
    {
        // Once the CRC variant is locked, noise one or two cycles after the last packet must not
        // be "mended" into another copy of it.
        var air = PactorEncoder.Fec(Bulletin, 100, 2);
        var end = air.End;
        air.End += 4;
        var frames = Receive(Air(air, noise: 0.1), out var receiver).OfType<PactorFrame>().ToList();

        Assert.NotNull(receiver.Crc);
        Assert.All(frames, f => Assert.True(f.Start / Rate < end - 0.9, $"packet at {f.Start / Rate:0.00} s after the end"));
        Assert.DoesNotContain(frames, f => f.Copies > 1);
    }

    [Fact]
    public void A_lone_packet_is_taken_for_a_chance_crc_match()
    {
        // On air, noise passed one of the CRC variants about once in 50 minutes per channel, but
        // always as a single packet; PACTOR never sends just one. The same packet twice counts.
        var lone = Receive(Air(PactorEncoder.Fec("CQ", 100, repeats: 1), noise: 0.05), out var receiver).OfType<PactorFrame>();
        Assert.Empty(lone);
        Assert.Null(receiver.Crc);

        var twice = Receive(Air(PactorEncoder.Fec("CQ", 100, repeats: 2), noise: 0.05), out receiver).OfType<PactorFrame>().ToList();
        Assert.Equal(2, twice.Count);
        Assert.NotNull(receiver.Crc);
    }

    [Fact]
    public void Memory_arq_restores_a_packet_whose_every_copy_was_hit()
    {
        // Master data packet 3 is not acknowledged and sent again one cycle later; a fade hits
        // each copy in a different place, so neither passes its CRC alone.
        var air = PactorEncoder.ArqExchange("DL0ABC", MasterText + MasterText, lostPackets: [3]);
        var first = 0.3 + (5 * 1.25);
        air.Fade(first + 0.20, first + 0.26);
        air.Fade(first + 1.25 + 0.55, first + 1.25 + 0.61);
        var events = Receive(Air(air, noise: 0.05), out _);

        var frames = events.OfType<PactorFrame>().ToList();
        var restored = Assert.Single(frames, f => f.Copies == 2);
        Assert.InRange(restored.Start / Rate, first + 1.25 - 0.01, first + 1.25 + 0.01);
        Assert.Equal(MasterText + MasterText, TextOf(frames.Where(f => !f.Status.Qrt)));
    }

    [Fact]
    public void Memory_arq_lets_the_clean_copy_outvote_a_long_fade_in_noise()
    {
        // In a fade the soft values are noise, but as large as a clean signal's; unweighted, they
        // outvoted the other copy often enough that 200 ms fades at this noise were mended only
        // 8 times in 12. Weighted by how far each bit stands over the noise, all 12.
        const double fade = 0.2;
        var restored = 0;
        for (var seed = 0; seed < 12; seed++)
        {
            var r = new Random(seed);
            var air = PactorEncoder.ArqExchange("DL0ABC", MasterText + MasterText, lostPackets: [3]);
            var first = 0.3 + (5 * 1.25);
            var a = 0.1 + (r.NextDouble() * (0.38 - fade));
            var b = 0.5 + (r.NextDouble() * (0.38 - fade));
            if (r.Next(2) == 1)
            {
                (a, b) = (b, a);
            }

            air.Fade(first + a, first + a + fade);
            air.Fade(first + 1.25 + b, first + 1.25 + b + fade);
            var frames = Receive(Air(air, noise: 0.3, seed: seed + 100), out _).OfType<PactorFrame>();
            restored += frames.Any(f => f.Copies == 2 && Math.Abs((f.Start / Rate) - first - 1.25) < 0.02) ? 1 : 0;
        }

        Assert.True(restored >= 11, $"mended {restored} of 12");
    }
}
