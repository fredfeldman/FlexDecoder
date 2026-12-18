using FlexDecoder.Dsp;
using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Hfdl.Tests;

/// <summary>
/// Guards the measured sensitivity (docs/measurements): a few points that must not get worse.
/// Full sweeps run with "fdscan sensitivity".
/// </summary>
public class HfdlSensitivityTests
{
    [Fact]
    public void Strong_bursts_decode_end_to_end_in_every_mode()
    {
        foreach (var mode in HfdlPhy.ModeByShift.Values)
        {
            var p = HfdlSensitivity.Measure(mode, HfChannelProfile.Awgn, snrDb: 20, trials: 2, seed: 7);
            Assert.Equal(2, p.EndToEnd);
            Assert.Equal(2, p.PrekeyEndToEnd);
            Assert.Equal(0, p.FalseCrc);
        }
    }

    [Fact]
    public void Decoder_alone_works_below_the_detector_threshold()
    {
        // Measured: 300 bps decodes 98 % at +2 dB in 3 kHz given the burst; the energy detector needs about +7 dB.
        var p = HfdlSensitivity.Measure(new HfdlMode(300, false), HfChannelProfile.Awgn, snrDb: 2, trials: 10, seed: 3);
        Assert.True(p.Decoded >= 8, $"decoded {p.Decoded}/10");
    }

    [Fact]
    public void Prekey_detector_decodes_below_the_noise()
    {
        // Measured: through the prekey detector, 300 bps decodes 100 % from -4 dB in 3 kHz; the energy detector path needs about +8 dB.
        var p = HfdlSensitivity.Measure(new HfdlMode(300, false), HfChannelProfile.Awgn, snrDb: -3, trials: 10, seed: 3);
        Assert.True(p.PrekeyEndToEnd >= 9, $"decoded {p.PrekeyEndToEnd}/10");
        Assert.Equal(0, p.EndToEnd);
    }

    [Fact]
    public void Sync_survives_flat_fading()
    {
        // Measured: with the A, A and T×9 sync metric, 300 bps on flat 1 Hz fading decodes 97 % at +4 dB
        // (87 % with the old two-peak test), matching what perfect sync gives.
        var p = HfdlSensitivity.Measure(new HfdlMode(300, false), HfChannelProfile.Flat, snrDb: 4, trials: 20, seed: 11);
        Assert.True(p.PrekeyEndToEnd >= 16, $"decoded {p.PrekeyEndToEnd}/20");
        Assert.True(p.PrekeyEndToEnd >= p.KnownSyncDecoded - 2, $"{p.PrekeyEndToEnd} with sync search, {p.KnownSyncDecoded} with known sync");
        Assert.Equal(0, p.FalseCrc);
    }

    [Fact]
    public void The_same_seed_gives_the_same_result()
    {
        var a = HfdlSensitivity.Measure(new HfdlMode(600, false), HfChannelProfile.Good, snrDb: 2, trials: 4, seed: 9);
        var b = HfdlSensitivity.Measure(new HfdlMode(600, false), HfChannelProfile.Good, snrDb: 2, trials: 4, seed: 9);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Nothing_decodes_far_below_the_noise()
    {
        var p = HfdlSensitivity.Measure(new HfdlMode(1800, false), HfChannelProfile.Awgn, snrDb: -10, trials: 3, seed: 5);
        Assert.Equal(0, p.Decoded);
        Assert.Equal(0, p.FalseCrc);
    }

    [Fact]
    public void Eb_n0_follows_the_bit_rate()
    {
        var p = new HfdlSensitivityPoint(new HfdlMode(300, false), "AWGN", 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(10, p.EbN0Db, 1e-9);
    }
}
