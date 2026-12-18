using FlexDecoder.Dsp;
using FlexDecoder.Simulation;

namespace FlexDecoder.Identify.Tests;

/// <summary>RS-ID tags: the code, finding a tag in noise and fading, and nothing found where none was sent.</summary>
public sealed class RsIdTests
{
    private static readonly Harness Shared = new();

    private const double CentreHz = 14_100_000;

    [Fact]
    public void Every_two_codewords_differ_in_at_least_13_symbols()
    {
        // RS(15,3) is MDS: distance 15 − 3 + 1. A wrong field or generator would break this.
        var words = RsId.Codes.Select(c => RsId.Encode(c.Code)).ToList();
        Assert.Equal(RsId.Codes.Count, RsId.Codes.Select(c => c.Code).Distinct().Count());
        for (var a = 0; a < words.Count; a++)
        {
            Assert.All(words[a], s => Assert.InRange(s, 0, 15));
            for (var b = a + 1; b < words.Count; b++)
            {
                var distance = words[a].Zip(words[b]).Count(p => p.First != p.Second);
                Assert.True(distance >= 13, $"{RsId.Codes[a].Tag} and {RsId.Codes[b].Tag} differ in {distance}");
            }
        }
    }

    /// <summary>
    /// A steady carrier or a two-tone FSK signal reads as one or two tones over and over. No codeword
    /// may come within the allowed errors of that (and the detector rejects fewer than 5 tones outright).
    /// THOR25's codeword is a single tone and is left undetectable.
    /// </summary>
    [Fact]
    public void No_codeword_is_near_a_carrier_or_a_two_tone_signal()
    {
        var undetectable = RsId.Codes.Where((_, i) => !RsId.Detectable(i)).Select(c => c.Tag);
        Assert.Equal(["THOR25"], undetectable);
        Assert.All(RsId.Codes.Where((_, i) => RsId.Detectable(i)), c =>
        {
            var counts = RsId.Encode(c.Code).GroupBy(s => s).Select(g => g.Count()).OrderDescending().ToList();
            Assert.True(counts.Count >= RsId.MinTones, $"{c.Tag} uses {counts.Count} tones");
            Assert.True(counts.Take(2).Sum() < RsId.Symbols - RsId.MaxErrors, $"{c.Tag}: two tones make {counts.Take(2).Sum()} of 15");
        });
    }

    [Theory]
    [InlineData("OLIVIA_8_500", "Olivia 8/500")]
    [InlineData("DOMINOEX_11_FEC", "DominoEX 11 FEC")]
    [InlineData("MODE_141A", "141A")]
    [InlineData("BPSK31", "BPSK31")]
    public void Tags_get_readable_names(string tag, string name) => Assert.Equal(name, RsId.DisplayName(tag));

    [Theory]
    [InlineData(72, false, -8, 1)]
    [InlineData(1, false, -12, 2)]
    [InlineData(145, true, -8, 3)]
    [InlineData(2119, false, -8, 4)]
    [InlineData(57, false, -14, 8)]
    [InlineData(57, false, -16, 9)]
    public void A_tag_is_found_in_noise_with_its_mode_and_centre(int code, bool reversed, double snrDb, int seed)
    {
        var capture = TagCapture(RsId.Modulate(code, SyntheticSignals.Rate, 0, reversed, silenceSymbols: 10), [], HfChannelProfile.Awgn, snrDb, seed);

        var tag = RsId.Find(capture, CentreHz - 300, CentreHz + 300);

        Assert.NotNull(tag);
        Assert.Equal(code, tag.Code);
        Assert.Equal(reversed, tag.Reversed);
        Assert.InRange(tag.FrequencyHz, CentreHz - 3, CentreHz + 3);
        Assert.InRange(tag.Offset.TotalSeconds, 0.7, 1.2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_tag_is_found_through_a_fading_channel(int seed)
    {
        var capture = TagCapture(RsId.Modulate(57, SyntheticSignals.Rate, 0, silenceSymbols: 10), [], HfChannelProfile.Moderate, 3, seed);

        var tag = RsId.Find(capture, CentreHz - 300, CentreHz + 300);

        Assert.Equal("MFSK16", tag?.Tag);
    }

    [Fact]
    public void A_tag_off_to_one_side_of_a_wide_region_is_found()
    {
        var capture = TagCapture(RsId.Modulate(74, SyntheticSignals.Rate, 0, silenceSymbols: 10), [], HfChannelProfile.Awgn, 0, 5);

        var tag = RsId.Find(capture, CentreHz - 2500, CentreHz + 400);

        Assert.Equal("OLIVIA_4_500", tag?.Tag);
        Assert.InRange(tag!.FrequencyHz, CentreHz - 3, CentreHz + 3);
    }

    [Fact]
    public void A_tag_in_a_region_wider_than_the_working_rate_is_found()
    {
        var capture = TagCapture(RsId.Modulate(57, SyntheticSignals.Rate, 0, silenceSymbols: 10), [], HfChannelProfile.Awgn, 0, 7);

        var tag = RsId.Find(capture, CentreHz - 9000, CentreHz + 3000);

        Assert.Equal("MFSK16", tag?.Tag);
        Assert.InRange(tag!.FrequencyHz, CentreHz - 3, CentreHz + 3);
    }

    [Fact]
    public void Nothing_is_found_in_bare_noise()
    {
        var capture = TagCapture(new float[2 * (int)(SyntheticSignals.Rate * 8)], [], HfChannelProfile.Awgn, 0, 6, noiseOnly: true);

        Assert.Null(RsId.Find(capture, CentreHz - 1500, CentreHz + 1500));
    }

    /// <summary>No signal the identifier knows reads as a tag, whatever its tones and keying.</summary>
    [Theory]
    [MemberData(nameof(SignalTypes))]
    public void No_known_signal_is_taken_for_a_tag(string type)
    {
        var signal = SyntheticSignals.Make(type, 8, new Random(11));
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, 20, 12);
        var half = type is "drm" or "ssb" or "link11clew" or "stanag4538" ? 5000 : 1500;

        var tag = RsId.Find(capture, signal.CentreHz - half, signal.CentreHz + half);

        Assert.Null(tag);
    }

    public static TheoryData<string> SignalTypes() => [.. SyntheticSignals.Types];

    [Fact]
    public void A_tag_for_a_known_mode_makes_that_mode_the_answer()
    {
        var signal = SyntheticSignals.Make("psk31", 10, new Random(21));
        var capture = TagCapture(RsId.Modulate(1, SyntheticSignals.Rate, 0, silenceSymbols: 5), signal.Iq, HfChannelProfile.Awgn, 10, 22);

        var result = Shared.Run(capture, CentreHz);

        Assert.NotNull(result);
        Assert.Equal(1, result.ModeTag?.Code);
        Assert.Equal("psk31", result.Best?.Signature.Id);
        Assert.Null(result.AnnouncedName);
    }

    [Fact]
    public void A_tag_for_a_mode_without_a_signature_names_the_signal()
    {
        var signal = SyntheticSignals.Make("psk31", 10, new Random(31));
        var capture = TagCapture(RsId.Modulate(72, SyntheticSignals.Rate, 0, silenceSymbols: 5), signal.Iq, HfChannelProfile.Awgn, 10, 32);

        var result = Shared.Run(capture, CentreHz);

        Assert.Equal("Olivia 8/500 (RS-ID)", result?.AnnouncedName);
    }

    [Fact]
    public void A_tag_raises_its_signature_over_a_better_match()
    {
        var sig = (string id) => new Candidate(new Core.Decoding.SignalSignature(id, id, null, default, default, new Core.Decoding.ValueRange(0, 1)), 0.5, 0, []);
        List<Candidate> candidates = [sig("rtty45") with { Confidence = 0.8 }, sig("psk31") with { Confidence = 0.2 }];
        var tag = new RsIdTag(1, "BPSK31", "psk31", CentreHz, TimeSpan.Zero, 0, false);

        var ranked = SignalIdentifier.Announced(candidates, tag);

        Assert.Equal("psk31", ranked[0].Signature.Id);
        Assert.InRange(ranked.Sum(c => c.Confidence), 0.999, 1.001);
    }

    /// <summary>The tag at unit amplitude scaled to the signal's power, then the signal, centred on <see cref="CentreHz"/>.</summary>
    private static SignalCapture TagCapture(float[] tag, float[] signal, HfChannelProfile profile, double snrDb, int seed, bool noiseOnly = false)
    {
        var scale = signal.Length > 0 ? (float)Math.Sqrt(SyntheticSignals.OnPower(signal)) : 1f;
        var iq = new float[tag.Length + signal.Length + (2 * (int)SyntheticSignals.Rate)];
        for (var i = 0; i < tag.Length; i++)
        {
            iq[i] = tag[i] * scale;
        }

        signal.CopyTo(iq, tag.Length);
        if (noiseOnly)
        {
            // Harness.Capture quotes the SNR against the on-power: a whisper of a tone gives it a level to scale the noise to.
            iq[0] = 1;
        }

        return Harness.Capture(new SyntheticSignal(noiseOnly ? "noise" : "rsid", iq, CentreHz), profile, snrDb, seed);
    }
}
