using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Beacon406.Tests;

public class ReceiverTests
{
    private const double Rate = 48_000;
    private const string Long = "8E3301E2402B002BBA863609670908";
    private const string Short = "56E6804002202009655250";

    /// <summary>Noise of density 1 per Hz, so a carrier of amplitude 10^(dB/20) is that many dB·Hz.</summary>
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

    private static void Add(float[] x, float[] signal, double atSeconds, double hz, double carrierToNoiseDb, double rate = Rate)
    {
        var at = (int)(atSeconds * rate);
        var a = Math.Pow(10, carrierToNoiseDb / 20);
        for (var i = 0; i < signal.Length / 2 && at + i < x.Length / 2; i++)
        {
            var (s, c) = Math.SinCos(1 + (2 * Math.PI * hz * i / rate));
            x[2 * (at + i)] += (float)(a * ((signal[2 * i] * c) - (signal[(2 * i) + 1] * s)));
            x[(2 * (at + i)) + 1] += (float)(a * ((signal[2 * i] * s) + (signal[(2 * i) + 1] * c)));
        }
    }

    private static List<BeaconBurst> Receive(float[] x, int block = 4800, double rate = Rate)
    {
        var receiver = new BeaconReceiver(rate, 16_000);
        var bursts = new List<BeaconBurst>();
        for (var i = 0; i < x.Length; i += 2 * block)
        {
            receiver.Process(x.AsSpan(i, Math.Min(2 * block, x.Length - i)), bursts);
        }

        receiver.Flush(bursts);
        return bursts;
    }

    [Theory]
    [InlineData(Long, false, 45, 0, 400)]
    [InlineData(Short, false, 45, -14_800, 396)]
    [InlineData(Long, true, 45, 15_300, 404)]
    [InlineData(Short, true, 34, 5_321, 402)]
    [InlineData(Long, false, 34, -9_876, 398.4)]
    [InlineData(Long, false, 90, 2_000, 401)]
    public void Reads_a_burst_anywhere_in_the_channel(string hex, bool selfTest, double db, double hz, double bitRate)
    {
        var x = Noise(2, 7);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(hex, selfTest), Rate, bitRate), 0.8, hz, db);
        var b = Assert.Single(Receive(x));
        Assert.Equal(hex, b.Bits.ToHex());
        Assert.Equal(selfTest, b.Bits[17]);
        Assert.True(b.SecondFieldValid);
        Assert.InRange(b.OffsetHz - hz, -3, 3);
        Assert.InRange((b.StartSample / Rate) - 0.8, -0.002, 0.002);
        Assert.InRange(b.CarrierToNoiseDb - db, -2, 2);
    }

    [Fact]
    public void Result_does_not_depend_on_block_size()
    {
        var x = Noise(2, 3);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate), 0.7, 3_000, 40);
        var expected = Assert.Single(Receive(x)).StartSample;
        Assert.Equal(expected, Assert.Single(Receive(x, 333)).StartSample);
        Assert.Equal(expected, Assert.Single(Receive(x, 50_000)).StartSample);
    }

    [Fact]
    public void Reads_two_beacons_at_once_beside_a_steady_carrier()
    {
        var x = Noise(3, 5);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate), 1.5, -6_000, 50);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Short), Rate), 1.6, -3_000, 42);
        var steady = new float[x.Length];
        for (var i = 0; i < steady.Length; i += 2)
        {
            steady[i] = 1;
        }

        Add(x, steady, 0, 7_000, 60);
        Assert.Equal([Long, Short], Receive(x).Select(b => b.Bits.ToHex()).OrderByDescending(h => h.Length));
    }

    [Theory]
    [InlineData(96_000)]
    [InlineData(50_000)]
    [InlineData(64_000)]
    public void Works_at_other_sample_rates(double rate)
    {
        var x = Noise(2, 9, rate);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), rate), 0.8, 4_000, 40, rate);
        Assert.Equal(Long, Assert.Single(Receive(x, rate: rate)).Bits.ToHex());
    }

    [Fact]
    public void Weak_bursts_are_read_and_never_as_something_else()
    {
        // C/S T.001 bursts at 33 dB·Hz carry about 6 dB per bit.
        var read = 0;
        for (var t = 0; t < 40; t++)
        {
            var x = Noise(1.6, 100 + t);
            Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate, 397 + (t * 0.15)), 0.7, (t - 20) * 700, 33);
            foreach (var b in Receive(x))
            {
                Assert.Equal(Long[..15], b.Bits.ToHex()[..15]);
                read++;
            }
        }

        Assert.True(read >= 38, $"{read} of 40");
    }

    [Fact]
    public void Noise_keyed_carriers_and_a_carrier_without_end_give_nothing()
    {
        Assert.Empty(Receive(Noise(20, 11)));
        var x = Noise(20, 12);
        for (var k = 0; k < 8; k++)
        {
            var keyed = new float[x.Length];
            for (var i = 0; i < keyed.Length; i += 2)
            {
                keyed[i] = (int)(i / 2 / Rate / (0.1 + (k * 0.09))) % 2 == 0 ? 1 : 0;
            }

            Add(x, keyed, 0, (k * 3_700) - 13_000, 35 + (4 * k));
        }

        Assert.Empty(Receive(x));

        // A message whose carrier was on long before and stays on after is not a beacon's burst.
        var burst = BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate);
        var y = new float[(int)(3 * Rate) * 2];
        for (var i = 0; i < y.Length; i += 2)
        {
            y[i] = 1;
        }

        burst.CopyTo(y, 2 * (int)(1.5 * Rate));
        var z = Noise(3, 13);
        Add(z, y, 0, 1_000, 50);
        Assert.Empty(Receive(z));
    }

    [Fact]
    public void Mode_reports_time_frequency_and_content()
    {
        var mode = new Beacon406DecoderMode();
        var messages = new List<DecodeEvent>();
        var tracker = new BeaconTracker();
        var alerts = 0;
        tracker.AlertStarted += (_, _) => alerts++;
        mode.MessageDecoded += (_, r) => tracker.Add(r);
        using var decoder = mode.CreateDecoder(new ChannelContext(406_031_000, Rate, "test", messages.Add));
        var x = Noise(4, 21);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long, selfTest: true), Rate), 0.7, -3_000, 45);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate), 1.7, -3_000, 45);
        Add(x, BeaconEncoder.Encode(BeaconBits.FromHex(Long), Rate), 2.9, -3_000, 45);
        var time = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        decoder.Process(x, time);
        decoder.Flush();

        Assert.Equal(3, messages.Count);
        var m = Assert.IsType<DecodedMessage>(messages[1]);
        Assert.InRange(m.FrequencyHz, 406_027_995, 406_028_005);
        Assert.InRange((m.Time - time).TotalSeconds, 1.69, 1.71);
        Assert.StartsWith("ELT DISTRESS ALERT: 1C6603C480FFBFF, France, aircraft 01E240, 42°57′40″N 001°22′00″E", m.Summary);
        Assert.Contains("self-test", ((DecodedMessage)messages[0]).Summary);
        Assert.Equal(1, alerts);
        Assert.Equal([2, 1], tracker.Snapshot().Select(b => b.Bursts));
        Assert.Equal(3, decoder.Stats.Decoded);

        tracker.Expire(time + BeaconTracker.MaxAge + TimeSpan.FromMinutes(1));
        Assert.Empty(tracker.Snapshot());
    }
}
