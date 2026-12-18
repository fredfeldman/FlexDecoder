using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlPreambleDetectorTests
{
    private const double Rate = 12_000;

    /// <summary>A burst after 1.5 s of noise, through the channel filter. Returns the I/Q and where the prekey starts.</summary>
    private static (float[] Iq, byte[] Octets, long PrekeyAt) Air(HfdlMode mode, double snrDb, double offsetHz, int seed, double tailSeconds = 6)
    {
        var random = new Random(seed);
        var octets = HfdlBurstEncoder.TestFrame(mode, random);
        var clean = HfdlBurstEncoder.Modulate(octets, mode);
        var lead = (int)(1.5 * Rate) + 17;
        var air = HfChannelSimulator.Apply(clean, Rate, HfChannelProfile.Awgn, HfChannelSimulator.MeanPower(clean), snrDb,
            offsetHz, lead, (int)(tailSeconds * Rate), random);
        return (new ChannelExtractor(Rate, ChannelExtractor.HfdlCarrierOffsetHz, 0).Process(air), octets, lead);
    }

    private static List<HfdlPreambleBurst> Run(float[] iq, int blockPairs)
    {
        var detector = new HfdlPreambleDetector(Rate);
        var found = new List<HfdlPreambleBurst>();
        for (var i = 0; i < iq.Length; i += 2 * blockPairs)
        {
            found.AddRange(detector.Process(iq.AsSpan(i, Math.Min(2 * blockPairs, iq.Length - i))));
        }

        found.AddRange(detector.Flush());
        return found;
    }

    [Fact]
    public void Finds_the_prekey_measures_the_carrier_and_the_window_decodes()
    {
        var mode = new HfdlMode(600, false);
        var (iq, octets, prekeyAt) = Air(mode, snrDb: 10, offsetHz: -27.4, seed: 1);

        var burst = Assert.Single(Run(iq, 4096), b => Math.Abs((b.Burst.StartSample / Rate) + b.PrekeyAt.TotalSeconds - (prekeyAt / Rate)) < 0.05);
        Assert.Equal(-27.4, burst.FrequencyOffsetHz, 1.5);
        Assert.Equal(HfdlPreambleDetector.LongestBurst.TotalSeconds + 0.4, burst.Burst.Duration.TotalSeconds, 0.01);

        var result = new HfdlBurstDecoder().Decode(burst);
        Assert.True(result.Decoded, result.Failure);
        Assert.Equal(mode, result.Mode);
        Assert.Equal(octets.AsSpan(0, HfdlFrame.SpduLength), result.Frame!.Octets.AsSpan(0, HfdlFrame.SpduLength));
    }

    [Fact]
    public void Block_size_does_not_change_the_result()
    {
        var (iq, _, _) = Air(new HfdlMode(1200, false), snrDb: 6, offsetHz: 12, seed: 2);
        var whole = Run(iq, iq.Length / 2);
        var small = Run(iq, 37);
        Assert.NotEmpty(whole);
        Assert.Equal(whole.Count, small.Count);
        for (var i = 0; i < whole.Count; i++)
        {
            Assert.Equal(whole[i].Burst.StartSample, small[i].Burst.StartSample);
            Assert.Equal(whole[i].FrequencyOffsetHz, small[i].FrequencyOffsetHz, 1e-3);
            Assert.Equal(whole[i].Burst.Samples, small[i].Burst.Samples);
        }
    }

    [Fact]
    public void Finds_bursts_far_below_the_energy_detector_threshold()
    {
        // The energy detector needs about +6 dB in 3 kHz; the prekey tone stands out well below the noise.
        var (iq, _, prekeyAt) = Air(new HfdlMode(300, false), snrDb: -6, offsetHz: 33, seed: 3);
        Assert.Contains(Run(iq, 4096), b => Math.Abs((b.Burst.StartSample / Rate) + b.PrekeyAt.TotalSeconds - (prekeyAt / Rate)) < 0.1);
    }

    [Fact]
    public void A_steady_carrier_is_not_a_prekey()
    {
        var random = new Random(4);
        var pairs = (int)(10 * Rate);
        var iq = new float[2 * pairs];
        for (var n = 0; n < pairs; n++)
        {
            var phase = 2 * Math.PI * 20 * n / Rate;
            iq[2 * n] = (float)(Math.Cos(phase) + (0.3 * HfChannelSimulator.Gaussian(random)));
            iq[(2 * n) + 1] = (float)(Math.Sin(phase) + (0.3 * HfChannelSimulator.Gaussian(random)));
        }

        Assert.Empty(Run(new ChannelExtractor(Rate, ChannelExtractor.HfdlCarrierOffsetHz, 0).Process(iq), 4096));
    }

    [Fact]
    public void Noise_rarely_triggers()
    {
        var random = new Random(5);
        var iq = new float[2 * (int)(60 * Rate)];
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] = (float)HfChannelSimulator.Gaussian(random);
        }

        Assert.True(Run(new ChannelExtractor(Rate, ChannelExtractor.HfdlCarrierOffsetHz, 0).Process(iq), 4096).Count <= 1);
    }

    [Fact]
    public void Noise_windows_do_not_sync()
    {
        // The sync threshold is set for a 1-in-1000 false sync per window.
        var random = new Random(7);
        var decoder = new HfdlBurstDecoder();
        var synced = 0;
        for (var w = 0; w < 40; w++)
        {
            var iq = new float[2 * (int)(5.4 * Rate)];
            for (var i = 0; i < iq.Length; i++)
            {
                iq[i] = (float)HfChannelSimulator.Gaussian(random);
            }

            var r = decoder.Decode(iq, Rate, new HfdlDecodeHint((random.NextDouble() * 100) - 50, TimeSpan.FromMilliseconds(200)));
            synced += r.Synced ? 1 : 0;
            Assert.False(r.Decoded);
        }

        Assert.True(synced <= 1, $"{synced} of 40 noise windows synced");
    }

    [Fact]
    public void Sync_threshold_grows_with_the_search()
    {
        var decoder = new HfdlBurstDecoder();
        var narrow = decoder.SyncThreshold(2_160);
        var wide = decoder.SyncThreshold(36_000);
        Assert.InRange(narrow, 15, 25);
        Assert.True(wide > narrow);
    }

    [Fact]
    public void A_window_cut_short_by_the_end_of_input_is_still_passed_on()
    {
        var (iq, _, _) = Air(new HfdlMode(600, false), snrDb: 10, offsetHz: 0, seed: 6, tailSeconds: 0.3);
        var burst = Assert.Single(Run(iq, 4096), b => b.Score > 15);
        Assert.True(burst.Burst.Duration < HfdlPreambleDetector.LongestBurst);
        Assert.True(new HfdlBurstDecoder().Decode(burst).Decoded);
    }
}
