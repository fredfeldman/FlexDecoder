using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Aprs.Tests;

public sealed class ModemTests(ITestOutputHelper output)
{
    private static List<Ax25Frame> Frames() => [.. Air.Packets.Select(Air.Frame)];

    [Fact]
    public void Clean_frames_come_back_exactly()
    {
        var frames = Frames();
        var heard = Air.Receive(Air.Stream(frames));

        Assert.Equal(frames.Select(f => f.ToOctets()), heard.Select(h => h.Frame.ToOctets()));
        Assert.Equal(frames.Select(f => f.ToMonitorString()), heard.Select(h => h.Frame.ToMonitorString()));
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(1500, 12)]
    [InlineData(-1500, 12)]
    [InlineData(2500, 15)]
    public void Frames_survive_noise_and_tuning_error(double offsetHz, double cnrDb)
    {
        var frames = Frames();
        var sent = Air.Stream(Enumerable.Repeat(frames, 4).SelectMany(f => f));
        var heard = 0;
        for (var seed = 1; seed <= 3; seed++)
        {
            var got = Air.Receive(Air.Channel(sent, cnrDb, offsetHz, seed));
            Assert.All(got, g => Assert.Contains(frames, f => f.ToOctets().SequenceEqual(g.Frame.ToOctets())));
            heard += got.Count;
        }

        output.WriteLine($"{offsetHz} Hz, C/N {cnrDb} dB: {heard} of {3 * 4 * frames.Count}");
        Assert.True(heard >= 0.9 * 3 * 4 * frames.Count, $"{heard} of {3 * 4 * frames.Count} frames");
    }

    [Theory]
    [InlineData(6)]
    [InlineData(-6)]
    [InlineData(9)]
    [InlineData(-9)]
    public void Tone_tilt_from_emphasis_is_tolerated(double spaceGainDb)
    {
        var frames = Frames();
        var heard = Air.Receive(Air.Channel(Air.Stream(frames, spaceGainDb: spaceGainDb), 20, 500, 7));
        Assert.Equal(frames.Count, heard.Count);
    }

    [Theory]
    [InlineData(2000)]
    [InlineData(5000)]
    public void Deviation_does_not_matter(double deviationHz)
    {
        var frames = Frames();
        var heard = Air.Receive(Air.Channel(Air.Stream(frames, deviationHz: deviationHz), 20, 0, 8));
        Assert.Equal(frames.Count, heard.Count);
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        // Two minutes of an open squelch: FM noise at full scale.
        var silence = new float[2 * (int)(120 * Air.Rate)];
        var heard = Air.Receive(Air.Channel(silence, 0, 0, 11));
        Assert.Empty(heard);
    }

    [Fact]
    public void Packets_that_fail_their_checksum_are_counted_once()
    {
        // Two good packets around two whose FCS is wrong: all four are heard, two decode.
        var frames = Frames();
        var gap = new float[2 * (int)(0.4 * Air.Rate)];
        float[] iq = [.. gap, .. AfskEncoder.Encode(frames[0], Air.Rate), .. gap, .. BadFcs(frames[1]), .. gap,
            .. BadFcs(frames[2]), .. gap, .. AfskEncoder.Encode(frames[3], Air.Rate), .. gap];
        var receiver = new AfskReceiver(Air.Rate);
        var found = new List<HdlcFrame>();
        for (var i = 0; i < iq.Length; i += 2000)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2000, iq.Length - i)), found);
        }

        Assert.Equal(2, found.Count);
        Assert.Equal(2, receiver.FailedFrames);
    }

    [Fact]
    public void Clean_packets_and_noise_count_no_failures()
    {
        var clean = new AfskReceiver(Air.Rate);
        var sent = Air.Channel(Air.Stream(Frames()), 20, 500, 3);
        clean.Process(sent, []);
        Assert.Equal(0, clean.FailedFrames);

        var noise = new AfskReceiver(Air.Rate);
        noise.Process(Air.Channel(new float[2 * (int)(60 * Air.Rate)], 0, 0, 11), []);
        Assert.Equal(0, noise.FailedFrames);
    }

    [Fact]
    public void Plug_in_stats_say_how_many_packets_were_heard_and_decoded()
    {
        var mode = new AprsDecoderMode();
        using var decoder = mode.CreateDecoder(new ChannelContext(AprsDecoderMode.NorthAmericaHz, Air.Rate, "test", _ => { }));
        var gap = new float[2 * (int)(0.4 * Air.Rate)];
        decoder.Process([.. gap, .. AfskEncoder.Encode(Frames()[0], Air.Rate), .. gap, .. BadFcs(Frames()[1]), .. gap],
            DateTimeOffset.UtcNow);

        Assert.Equal(2, decoder.Stats.Found);
        Assert.Equal(1, decoder.Stats.Decoded);
    }

    /// <summary>A frame as FM I/Q whose FCS is off by one bit, as a burst corrupted on the air reads.</summary>
    private static float[] BadFcs(Ax25Frame frame)
    {
        var octets = Ax25Fcs.Append(frame.ToOctets());
        octets[^1] ^= 0x10;
        var line = HdlcEncoder.Nrzi(HdlcEncoder.Encode(octets, 32));
        var samplesPerBit = Air.Rate / Bell202.Baud;
        var audio = new float[(int)Math.Ceiling(line.Length * samplesPerBit)];
        var phase = 0.0;
        for (var i = 0; i < audio.Length; i++)
        {
            var mark = line[Math.Min(line.Length - 1, (int)(i / samplesPerBit))];
            phase += 2 * Math.PI * (mark ? Bell202.MarkHz : Bell202.SpaceHz) / Air.Rate;
            audio[i] = (float)Math.Sin(phase);
        }

        return AfskEncoder.Fm(audio, Air.Rate);
    }

    [Fact]
    public void Sensitivity_curve()
    {
        var frames = Frames();
        var sent = Air.Stream(Enumerable.Repeat(frames, 5).SelectMany(f => f));
        foreach (var cnr in new[] { 6.0, 8, 10, 12, 14 })
        {
            var receiver = new AfskReceiver(Air.Rate);
            var found = new List<HdlcFrame>();
            receiver.Process(Air.Channel(sent, cnr, 800, 21), found);
            output.WriteLine($"C/N {cnr} dB in 16 kHz: {found.Count} of {5 * frames.Count}, {receiver.FailedFrames} counted as failed");
        }
    }

    [Fact]
    public void Plug_in_decodes_144_390_from_a_wide_stream()
    {
        // A 96 kHz stream centred 30 kHz below the APRS frequency, as a panadapter would give.
        const double streamRate = 96_000;
        const double centre = AprsDecoderMode.NorthAmericaHz - 30_000;
        var frames = Frames();
        var baseband = Air.Stream(frames, rate: streamRate);
        var stream = Air.Channel(baseband, 14, 30_000 + 1200, 5, streamRate);

        var mode = new AprsDecoderMode();
        var extractor = new ChannelExtractor(streamRate, centre, AprsDecoderMode.NorthAmericaHz,
            mode.Channel.SignalOffsetHz, mode.Channel.PassbandHalfWidthHz, mode.Channel.TargetRate);
        Assert.Equal(24_000, extractor.OutputRate);

        var start = new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero);
        var messages = new List<DecodedMessage>();
        var receptions = new List<AprsReception>();
        mode.PacketDecoded += (_, r) => receptions.Add(r);
        using var decoder = mode.CreateDecoder(new ChannelContext(AprsDecoderMode.NorthAmericaHz, extractor.OutputRate, "test",
            e => messages.Add(Assert.IsType<DecodedMessage>(e))));
        const int block = 9600;
        var first = 0L;
        for (var i = 0; i < stream.Length; i += 2 * block)
        {
            var channel = extractor.Process(stream.AsSpan(i, Math.Min(2 * block, stream.Length - i)));
            decoder.Process(channel, start + TimeSpan.FromSeconds(first / extractor.OutputRate));
            first += channel.Length / 2;
        }

        decoder.Flush();
        Assert.Equal(frames.Count, messages.Count);
        Assert.Equal(frames.Count, receptions.Count);
        Assert.All(messages, m => Assert.Equal("aprs", m.ModeId));
        Assert.Equal(frames[0].ToMonitorString(), messages[0].Raw);
        Assert.Equal("N0CALL-9: position 49°03.50'N 072°01.75'W, house, Test 001234", messages[0].Summary);

        // The first packet's opening flag ends 0.4 s of silence + 32 flags (213 ms) in.
        Assert.InRange((messages[0].Time - start).TotalSeconds - (0.4 + (32 * 8 / 1200.0)), -0.005, 0.005);
        Assert.Equal(frames.Count, decoder.Stats.Decoded);
    }
}
