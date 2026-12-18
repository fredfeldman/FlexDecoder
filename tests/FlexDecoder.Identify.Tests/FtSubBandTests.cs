using FlexDecoder.Modes.Ft8;
using Xunit;

namespace FlexDecoder.Identify.Tests;

/// <summary>
/// A busy FT8 sub-band: dozens of 50 Hz signals side by side, which the detector finds as one
/// region 3 kHz wide. Its features fit no single signal's signature, so it is tried on its
/// published channel, and only the region's own messages count.
/// </summary>
public sealed class FtSubBandTests
{
    private const double Rate = 24000;
    private const double DialHz = 7_074_000;
    private const double CentreHz = 7_075_000;

    private static readonly DateTimeOffset Minute = new(2026, 12, 11, 2, 0, 0, TimeSpan.Zero);

    private static readonly string[] Texts =
        ["CQ K1ABC FN42", "K1ABC W9XYZ EN37", "W9XYZ K1ABC -11", "K1ABC W9XYZ R-09", "W9XYZ K1ABC RR73", "CQ DX G4ABC IO91",
         "G4ABC N0XYZ EM28", "N0XYZ G4ABC -05", "CQ W1AW FN31", "W1AW KB9ZM R+17"];

    /// <summary>
    /// <paramref name="seconds"/> from <paramref name="startSeconds"/> past the minute: FT8 in
    /// every slot, <paramref name="perSlot"/> signals spread over the 3 kHz above the dial, and a
    /// steady carrier 500 Hz below the dial (no FT8 there).
    /// </summary>
    private static SignalCapture Busy(double startSeconds, double seconds, int perSlot, int seed)
    {
        var random = new Random(seed);
        var n = (int)(seconds * Rate);
        var iq = new float[2 * n];
        for (var slot = -15.0; slot < startSeconds + seconds; slot += 15)
        {
            for (var k = 0; k < perSlot; k++)
            {
                var audio = 200 + (k * 2600.0 / perSlot) + (random.NextDouble() * 60);
                var tones = FtxProtocol.Ft8.Tones(Ft8Message.Pack(Texts[random.Next(Texts.Length)])!);
                var wave = Ft8Waveform.Generate(tones, Rate, DialHz + audio - CentreHz, random.NextDouble() * 6);
                var gain = (float)(0.3 * Math.Pow(10, -random.NextDouble() / 2));
                var at = (int)Math.Round((slot + 0.5 + (random.NextDouble() * 0.4) - startSeconds) * Rate);
                for (var i = 0; i < wave.Length / 2; i++)
                {
                    var j = at + i;
                    if (j >= 0 && j < n)
                    {
                        iq[2 * j] += gain * wave[2 * i];
                        iq[(2 * j) + 1] += gain * wave[(2 * i) + 1];
                    }
                }
            }
        }

        for (var i = 0; i < n; i++)
        {
            var phase = 2 * Math.PI * (DialHz - 500 - CentreHz) * i / Rate;
            iq[2 * i] += (float)(0.2 * Math.Cos(phase)) + (float)(0.01 * Gaussian(random));
            iq[(2 * i) + 1] += (float)(0.2 * Math.Sin(phase)) + (float)(0.01 * Gaussian(random));
        }

        return new SignalCapture(iq, Rate, CentreHz, Minute + TimeSpan.FromSeconds(startSeconds), "test");
    }

    private static double Gaussian(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    private static DetectedSignal SubBand(Harness harness, SignalCapture capture) =>
        harness.Identifier.Detect(capture).Where(r => r.LowHz < DialHz + 3000 && r.HighHz > DialHz).MaxBy(r => r.WidthHz)!;

    [Theory]
    [InlineData(7.0, 1)] // falls mid-slot: the last 17 s once held no whole transmission
    [InlineData(1.0, 2)]
    public void A_busy_ft8_sub_band_is_identified_as_ft8(double startSeconds, int seed)
    {
        var harness = new Harness();
        var capture = Busy(startSeconds, 30, 16, seed);
        var region = SubBand(harness, capture);
        Assert.True(region.WidthHz > 2000, $"region {region.LowHz:0}–{region.HighHz:0}");

        var result = harness.Identifier.Identify(capture, region.LowHz, region.HighHz);
        Assert.Equal("ft8", result.Best?.Signature.Id);
        Assert.True(result.Confirmed, result.Best?.Probe?.Text);
    }

    [Theory]
    [InlineData(7_074_500, 7_076_500, 26)] // in the FT8 sub-band
    [InlineData(7_047_800, 7_048_200, 12)] // in the FT4 sub-band
    [InlineData(7_026_000, 7_122_000, 26)] // a 96 kHz pan holding both
    [InlineData(8_313_000, 8_315_000, 0)] // no slot mode published there
    public void A_capture_is_long_enough_for_the_slot_modes_published_in_its_band(double lowHz, double highHz, double seconds) =>
        Assert.Equal(seconds, new Harness().Identifier.CaptureSecondsFor(lowHz, highHz));

    [Fact]
    public void A_short_capture_still_names_ft8_but_does_not_confirm_it()
    {
        var harness = new Harness();
        var capture = Busy(7, 10, 16, 3);
        var region = SubBand(harness, capture);

        var result = harness.Identifier.Identify(capture, region.LowHz, region.HighHz);
        Assert.Equal("ft8", result.Best?.Signature.Id);
        Assert.False(result.Confirmed);
        Assert.Contains("26 s", result.Best?.Probe?.Text);
    }

    [Fact]
    public void A_signal_beside_the_sub_band_is_not_confirmed_by_the_sub_band_s_messages()
    {
        var harness = new Harness();
        var capture = Busy(1, 30, 16, 4);
        var carrier = harness.Identifier.Detect(capture).Single(r => r.HighHz < DialHz && r.LowHz > DialHz - 700);

        var result = harness.Identifier.Identify(capture, carrier.LowHz, carrier.HighHz);
        Assert.DoesNotContain(result.Candidates, c => c.Signature.ModeId is "ft8" && c.Probe is { Confirmed: true });
    }
}
