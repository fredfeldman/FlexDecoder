using FlexDecoder.Dsp;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Wefax.Tests;

/// <summary>WEFAX through AWGN and Watterson fading; SNR in 3 kHz.</summary>
public sealed class WefaxSensitivityTests(ITestOutputHelper output)
{
    /// <summary>(found, aligned from phasing, mean pixel error 0–255) for one 120-line chart.</summary>
    public static (bool Found, bool Phased, double Error) Measure(HfChannelProfile profile, double snrDb, int seed)
    {
        var chart = WefaxTests.Chart(1809, 120);
        var clean = WefaxEncoder.Encode(chart, WefaxTests.Rate, clockPpm: 150);
        var iq = HfChannelSimulator.Apply(clean, WefaxTests.Rate, profile, 1, snrDb, 0, 0, 0, new Random(seed));
        var events = WefaxTests.Receive(iq);
        var image = events.OfType<WefaxFinished>().FirstOrDefault()?.Image;
        return image is null ? (false, false, 128) : (true, image.Alignment == "phasing", WefaxTests.Error(chart, image.Lines));
    }

    [Fact]
    public void Chart_is_found_and_aligned_at_5_db_awgn()
    {
        var (found, phased, error) = Measure(HfChannelProfile.Awgn, 5, 1);
        Assert.True(found && phased && error < 50, $"found {found}, phased {phased}, error {error:0}");
    }

    [Fact]
    public void Chart_survives_moderate_fading_at_15_db()
    {
        var (found, phased, error) = Measure(HfChannelProfile.Moderate, 15, 1);
        Assert.True(found && phased && error < 40, $"found {found}, phased {phased}, error {error:0}");
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sweep()
    {
        output.WriteLine("profile    SNR3k  found  phased  error");
        foreach (var profile in new[] { HfChannelProfile.Awgn, HfChannelProfile.Moderate, HfChannelProfile.Poor, HfChannelProfile.Flutter })
        {
            foreach (var snr in new double[] { -5, 0, 5, 10, 15, 20, 25 })
            {
                var results = Enumerable.Range(0, 3).Select(s => Measure(profile, snr, 10 + s)).ToList();
                output.WriteLine($"{profile.Name,-10} {snr,5}  {results.Count(r => r.Found)}/3    {results.Count(r => r.Phased)}/3    {results.Average(r => r.Error),5:0}");
            }
        }
    }
}
