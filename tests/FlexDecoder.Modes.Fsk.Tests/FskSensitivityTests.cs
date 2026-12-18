using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Dsc;
using FlexDecoder.Modes.Fsk.Navtex;
using FlexDecoder.Modes.Fsk.Sitor;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Fsk.Tests;

/// <summary>
/// NAVTEX and DSC through AWGN and Watterson fading. SNR is in 3 kHz, as for the HF modems;
/// 100 Bd FSK has its noise bandwidth near 100 Hz, so add about 15 dB for SNR in that.
/// </summary>
public sealed class FskSensitivityTests(ITestOutputHelper output)
{
    private static float[] Channel(bool[] bits, HfChannelProfile profile, double snrDb, int seed)
    {
        const double rate = NavtexTests.Rate;
        var clean = FskModulator.Modulate(bits, rate, 100, 170, 20);
        var power = HfChannelSimulator.MeanPower(clean);
        var pad = (int)(0.5 * rate);
        return HfChannelSimulator.Apply(clean, rate, profile, power, snrDb, 0, pad, pad, new Random(seed));
    }

    /// <summary>Character error rate of a NAVTEX message body, 1 when the message was not found at all.</summary>
    public static double NavtexCer(HfChannelProfile profile, double snrDb, int trials, int seed)
    {
        var expected = NavtexTests.Body.Replace("\r", "");
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'E', 15, NavtexTests.Body), phasingPairs: 60);
        var total = 0.0;
        for (var t = 0; t < trials; t++)
        {
            var (_, messages, _) = NavtexTests.Receive(Channel(bits, profile, snrDb, seed + t));
            var got = messages.FirstOrDefault()?.Text.Replace("\r", "");
            total += got is null ? 1 : Cer(expected, got);
        }

        return total / trials;
    }

    /// <summary>Fraction of DSC calls decoded with a good ECC and the right content.</summary>
    public static double DscSuccess(HfChannelProfile profile, double snrDb, int trials, int seed)
    {
        var bits = DscEncoder.Encode(DscTests.Distress);
        var good = 0;
        for (var t = 0; t < trials; t++)
        {
            var receiver = new SyncFskReceiver(NavtexTests.Rate);
            var dsc = new DscReceiver();
            var symbols = new List<FskSymbol>();
            var frames = new List<DscFrame>();
            var iq = Channel(bits, profile, snrDb, seed + t);
            for (var i = 0; i < iq.Length; i += 800)
            {
                symbols.Clear();
                receiver.Process(iq.AsSpan(i, Math.Min(800, iq.Length - i)), symbols);
                dsc.Add(symbols, frames);
            }

            if (frames.Any(f => f.EccOk && DscParser.Parse(f) is { IsDistress: true, From: "366123450" }))
            {
                good++;
            }
        }

        return (double)good / trials;
    }

    /// <summary>Edit distance over the expected length: dropped and extra characters count.</summary>
    private static double Cer(string expected, string got)
    {
        var prev = new int[got.Length + 1];
        var cur = new int[got.Length + 1];
        for (var j = 0; j <= got.Length; j++)
        {
            prev[j] = j;
        }

        for (var i = 1; i <= expected.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= got.Length; j++)
            {
                cur[j] = Math.Min(Math.Min(cur[j - 1], prev[j]) + 1, prev[j - 1] + (expected[i - 1] == got[j - 1] ? 0 : 1));
            }

            (prev, cur) = (cur, prev);
        }

        return Math.Min(1, (double)prev[got.Length] / expected.Length);
    }

    [Fact]
    public void Navtex_is_clean_at_minus_3_db_awgn()
    {
        var cer = NavtexCer(HfChannelProfile.Awgn, -3, 4, 1);
        Assert.True(cer < 0.01, $"CER {cer:P1}");
    }

    [Fact]
    public void Navtex_survives_moderate_fading_at_10_db()
    {
        var cer = NavtexCer(HfChannelProfile.Moderate, 10, 4, 1);
        Assert.True(cer < 0.08, $"CER {cer:P1}");
    }

    [Fact]
    public void Dsc_decodes_at_minus_3_db_awgn() =>
        Assert.True(DscSuccess(HfChannelProfile.Awgn, -3, 6, 1) >= 5.0 / 6);

    [Fact]
    public void Dsc_decodes_most_calls_in_moderate_fading_at_10_db() =>
        Assert.True(DscSuccess(HfChannelProfile.Moderate, 10, 10, 1) >= 0.7);

    /// <summary>The full table for the roadmap: dotnet test --filter Category=Sweep.</summary>
    [Fact]
    [Trait("Category", "Sweep")]
    public void Sweep()
    {
        double[] snrs = [-15, -12, -9, -6, -3, 0, 3, 6, 10, 15, 20];
        output.WriteLine("profile    SNR3k  NAVTEX-CER  DSC-ok");
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Good, HfChannelProfile.Moderate, HfChannelProfile.Poor, HfChannelProfile.Flutter })
        {
            foreach (var snr in snrs)
            {
                output.WriteLine($"{profile.Name,-10} {snr,5}  {NavtexCer(profile, snr, 4, 100),9:P1}  {DscSuccess(profile, snr, 10, 200),6:P0}");
            }
        }
    }
}
