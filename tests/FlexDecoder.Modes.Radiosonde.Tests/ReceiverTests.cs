using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Radiosonde.Tests;

public class ReceiverTests
{
    private const double Rate = 120_000;

    /// <summary>Noise of density 1 per Hz, so a signal of amplitude 10^(dB/20) is that many dB·Hz.</summary>
    private static float[] Noise(double seconds, int seed, double rate = Rate)
    {
        var random = new Random(seed);
        var x = new float[2 * (int)(seconds * rate)];
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = (float)(Math.Sqrt(rate / 2) * HfChannelSimulator.Gaussian(random));
        }

        return x;
    }

    private static void Add(float[] x, float[] signal, double atSeconds, double hz, double carrierToNoiseDb, double rate = Rate, bool inverted = false)
    {
        var at = (int)(atSeconds * rate);
        var a = Math.Pow(10, carrierToNoiseDb / 20);
        for (var i = 0; i < signal.Length / 2 && at + i < x.Length / 2; i++)
        {
            var (s, c) = Math.SinCos(1 + (2 * Math.PI * hz * i / rate));
            var (re, im) = (signal[2 * i], inverted ? -signal[(2 * i) + 1] : signal[(2 * i) + 1]);
            x[2 * (at + i)] += (float)(a * ((re * c) - (im * s)));
            x[(2 * (at + i)) + 1] += (float)(a * ((re * s) + (im * c)));
        }
    }

    private static List<SondeFrame> Receive(float[] x, int block = 5000, double rate = Rate, double half = 50_000)
    {
        var receiver = new SondeReceiver(rate, half);
        var frames = new List<SondeFrame>();
        for (var i = 0; i < x.Length; i += 2 * block)
        {
            receiver.Process(x.AsSpan(i, Math.Min(2 * block, x.Length - i)), frames);
        }

        receiver.Flush(frames);
        return frames;
    }

    private static string Serial(SondeFrame f) => Rs41Telemetry.Parse(f.Blocks)!.Serial;

    private static float[] OffTheAir(string hex, double rate = Rate, double index = 0.8, double bitRate = 4800)
    {
        var frame = Convert.FromHexString(hex);
        Rs41Frame.Whiten(frame);
        return Gfsk.Transmission(frame, rate, index, bitRate);
    }

    [Theory]
    [InlineData(0, 0.8, 4800, 60, false)]
    [InlineData(-48_000, 0.6, 4799.5, 45.5, false)]
    [InlineData(49_500, 1.0, 4800.5, 48.5, false)]
    [InlineData(12_345, 0.7, 4800.4, 45.5, true)]
    [InlineData(-3_000, 0.8, 4800, 90, false)]
    public void Follows_a_sonde_anywhere_in_the_channel(double hz, double index, double bitRate, double db, bool inverted)
    {
        var x = Noise(5, 3);
        for (var k = 0; k < 4; k++)
        {
            Add(x, OffTheAir(k % 2 == 0 ? FrameTests.Standard : FrameTests.Extended, Rate, index, bitRate), 0.1 + k, hz, db, inverted: inverted);
        }

        // The first second goes into noticing it.
        var frames = Receive(x);
        Assert.Equal(["K4020244", "K1930293", "K4020244"], frames.Select(Serial));
        Assert.All(frames, f => Assert.InRange(f.OffsetHz - hz, -40, 40));
        Assert.InRange((frames[0].StartSample / Rate) - 1.1 - (320 / bitRate), -0.0001, 0.0001);
        if (db < 60)
        {
            Assert.All(frames, f => Assert.InRange(f.SnrDb - (db - 34.8), -1.5, 1.5));
        }
    }

    [Fact]
    public void Result_does_not_depend_on_block_size()
    {
        var x = Noise(4, 4);
        for (var k = 0; k < 3; k++)
        {
            Add(x, OffTheAir(FrameTests.Standard), 0.3 + k, 20_000, 50);
        }

        var expected = Receive(x).Select(f => f.StartSample).ToList();
        Assert.Equal(2, expected.Count);
        Assert.Equal(expected, Receive(x, 137).Select(f => f.StartSample));
        Assert.Equal(expected, Receive(x, 200_000).Select(f => f.StartSample));
    }

    [Fact]
    public void Several_sondes_beside_a_carrier()
    {
        var x = Noise(4, 5);
        var carrier = new float[x.Length];
        for (var i = 0; i < carrier.Length; i += 2)
        {
            carrier[i] = 1;
        }

        Add(x, carrier, 0, -30_000, 70);
        for (var k = 0; k < 3; k++)
        {
            Add(x, OffTheAir(FrameTests.Standard), 0.1 + k, 10_000, 65);
            Add(x, OffTheAir(FrameTests.Extended), 0.05 + k, 25_000, 47);
        }

        Assert.Equal(["K1930293", "K1930293", "K4020244", "K4020244"], Receive(x).Select(Serial).Order());
    }

    [Theory]
    [InlineData(48_000)]
    [InlineData(37_500)]
    [InlineData(50_000)]
    public void Narrow_streams(double rate)
    {
        var x = Noise(3, 6, rate);
        Add(x, OffTheAir(FrameTests.Standard, rate), 0.1, 4_000, 47, rate);
        Add(x, OffTheAir(FrameTests.Standard, rate), 1.1, 4_000, 47, rate);
        Assert.Equal("K1930293", Serial(Assert.Single(Receive(x, rate: rate, half: 6_000))));
    }

    [Fact]
    public void Noise_gives_nothing() => Assert.Empty(Receive(Noise(20, 7)));

    [Fact]
    public void Mode_tells_every_tenth_frame_and_tracks_them_all()
    {
        var mode = new RadiosondeChannelMode();
        var tracker = new SondeTracker();
        mode.FrameDecoded += (_, r) => tracker.Add(r);
        var messages = new List<DecodedMessage>();
        const double Narrow = 48_000;
        using var decoder = mode.CreateDecoder(new ChannelContext(403_500_000, Narrow, "test", e => messages.Add((DecodedMessage)e)));
        using var other = mode.CreateDecoder(new ChannelContext(403_500_000, Narrow, "second stream", e => messages.Add((DecodedMessage)e)));
        var x = Noise(13, 8, Narrow);
        for (var k = 0; k < 13; k++)
        {
            Add(x, Gfsk.Transmission(Sonde.Frame("S1234567", 500 + k, 1000 + (5 * k)), Narrow), 0.1 + k, 1_500, 55, Narrow);
        }

        var time = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        decoder.Process(x, time);
        decoder.Flush();
        other.Process(x, time);
        other.Flush();

        Assert.Equal(2, messages.Count);
        Assert.InRange(messages[0].FrequencyHz, 403_501_450, 403_501_550);
        Assert.InRange((messages[0].Time - time).TotalSeconds, 1.16, 1.17);
        Assert.StartsWith("RS41 S1234567: 33.5000°S 70.2500°W, 1005 m, rising 5.0 m/s", messages[0].Summary);
        Assert.Equal(12, decoder.Stats.Decoded);
        var sonde = Assert.Single(tracker.Snapshot());
        Assert.Equal(12, sonde.Frames);
        Assert.Equal(1060, sonde.Last.Telemetry.AltitudeM, 1);
        Assert.InRange(sonde.Track.Count, 2, 3);
        tracker.Expire(time + SondeTracker.MaxAge + TimeSpan.FromMinutes(1));
        Assert.Empty(tracker.Snapshot());
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void Channels_cover_the_band_without_overlap_behind_the_switch()
    {
        var settings = new Settings();
        var mode = new RadiosondeDecoderMode(settings);
        var channels = mode.AutoChannelFrequencies;

        // Sondes are set to multiples of 10 kHz: each belongs to one channel, clear of its edge.
        for (var hz = 400_000_000; hz < 406_000_000; hz += 10_000)
        {
            Assert.Single(channels, c => Math.Abs(c - hz) <= 95_000);
            Assert.Single(channels, c => Math.Abs(c - hz) <= 100_000);
        }

        Assert.True(mode.Channel.PassbandHalfWidthHz > 100_000);
        settings.Current.Radiosonde.Enabled = false;
        Assert.Empty(mode.AutoChannelFrequencies);
    }
}
