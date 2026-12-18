using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag.Tests;

public class MilStd110ATests
{
    private const string Text = "MIL STD 188 110A TRIAL MESSAGE 0123456789 THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG. ";

    [Fact]
    public void Interleaver_fetch_follows_the_standard_example()
    {
        // 5.3.2.3.5: at 2400 bps long, the second bit comes from row 1, column 559, the third from row 2, column 542.
        var mode = new MilStd110AMode(2400, MilStd110AInterleave.Long);
        var order = MilStd110AInterleaver.FetchOrder(mode);
        Assert.Equal(40 * 576, order.Length);
        Assert.Equal(order.Length, order.Distinct().Count());
        (int Row, int Column) Where(int k) => (9 * (k % 40) % 40, k / 40);
        Assert.Equal((0, 0), Where(order[0]));
        Assert.Equal((1, 559), Where(order[1]));
        Assert.Equal((2, 542), Where(order[2]));
        Assert.Equal((0, 1), Where(order[40])); // the row wraps: next column
    }

    [Fact]
    public void Count_symbols_follow_the_standard_example()
    {
        Assert.Equal((5, 5, 7), MilStd110A.Count(23)); // 5.3.2.3.7.2.1 note
        Assert.Equal(23, MilStd110A.Count(5, 5, 7));
        Assert.Equal((4, 4, 6), MilStd110A.Count(2));
    }

    [Fact]
    public void Data_scrambler_is_160_symbols_using_all_eight_values()
    {
        var s = MilStd110A.DataScrambler;
        Assert.Equal(160, s.Count);
        Assert.All(Enumerable.Range(0, 8), v => Assert.InRange(s.Count(x => x == v), 8, 40));
    }

    [Fact]
    public void Designators_round_trip()
    {
        foreach (var mode in MilStd110AMode.All.Where(m => m.Interleave != MilStd110AInterleave.Zero))
        {
            var (d1, d2) = mode.Designators;
            Assert.Equal(mode, MilStd110A.FromDesignators(d1, d2));
        }

        Assert.Null(MilStd110A.FromDesignators(7, 7)); // 2400 bps secure voice
    }

    public static TheoryData<int, MilStd110AInterleave> Modes => new()
    {
        { 75, MilStd110AInterleave.Short }, { 150, MilStd110AInterleave.Short }, { 300, MilStd110AInterleave.Short },
        { 600, MilStd110AInterleave.Short }, { 1200, MilStd110AInterleave.Short }, { 2400, MilStd110AInterleave.Short },
        { 600, MilStd110AInterleave.Zero }, { 2400, MilStd110AInterleave.Zero }, { 4800, MilStd110AInterleave.Short },
        { 1200, MilStd110AInterleave.Long }, { 75, MilStd110AInterleave.Long },
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public void Decodes_a_clean_message(int rate, MilStd110AInterleave interleave)
    {
        var mode = new MilStd110AMode(rate, interleave);
        var message = rate == 75 ? Text[..40] : Text + Text;
        var result = Run(mode, message, HfChannelProfile.Awgn, 30, 0, rate);
        var preamble = Assert.Single(result, m => m.Summary.StartsWith("Preamble:", StringComparison.Ordinal));
        Assert.Contains($"{rate} bps", preamble.Summary, StringComparison.Ordinal);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        Assert.Equal(message, decoded.Raw);
        Assert.Contains(decoded.Fields, f => f is { Key: "Ended", Value: "EOM" });
        Assert.Contains(decoded.Fields, f => f.Key == "Rate" && f.Value == mode.ToString());
    }

    [Theory]
    [InlineData(600, 5.0, 60.0)]
    [InlineData(2400, 15.0, -45.0)]
    [InlineData(75, 0.0, 30.0)]
    public void Decodes_with_noise_and_a_carrier_offset(int rate, double snrDb, double offsetHz)
    {
        var mode = new MilStd110AMode(rate, MilStd110AInterleave.Short);
        var message = rate == 75 ? Text[..30] : Text + Text;
        var result = Run(mode, message, HfChannelProfile.Awgn, snrDb, offsetHz, 11);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        Assert.Equal(message, decoded.Raw);
    }

    [Fact]
    public void Decodes_1200_bps_through_moderate_fading()
    {
        var mode = new MilStd110AMode(1200, MilStd110AInterleave.Long);
        var message = string.Concat(Enumerable.Repeat(Text, 8));
        var result = Run(mode, message, HfChannelProfile.Moderate, 15, 20, 3);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        var same = decoded.Raw!.Zip(message).Count(p => p.First == p.Second);
        Assert.True(same >= 0.95 * message.Length, $"{same} of {message.Length} characters right: {decoded.Raw}");
    }

    [Fact]
    public void Two_transmissions_in_a_row_are_both_decoded()
    {
        var first = MilStd110AEncoder.Transmit(new MilStd110AMode(600, MilStd110AInterleave.Short), Stanag4285Encoder.AsciiBits("FIRST " + Text), 9600);
        var second = MilStd110AEncoder.Transmit(new MilStd110AMode(2400, MilStd110AInterleave.Short), Stanag4285Encoder.AsciiBits("SECOND " + Text), 9600);
        var iq = first.Concat(new float[2 * 9600]).Concat(second).ToArray();
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 25, 10, 2), 9600);
        var messages = result.Where(m => m.Fields.Any(f => f.Key == "Ended")).Select(m => m.Raw).ToList();
        Assert.Equal(["FIRST " + Text, "SECOND " + Text], messages);
    }

    [Fact]
    public void Channel_at_12_kHz_is_resampled()
    {
        var mode = new MilStd110AMode(300, MilStd110AInterleave.Short);
        var iq = MilStd110AEncoder.Transmit(mode, Stanag4285Encoder.AsciiBits(Text), 12_000);
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 20, -25, 4, 12_000), 12_000);
        Assert.Contains(result, m => m.Raw == Text);
    }

    [Fact]
    public void Noise_alone_finds_nothing()
    {
        var silence = new float[2 * 9600 * 10];
        var noise = HfChannelSimulator.Apply(silence, 9600, HfChannelProfile.Awgn, 1, 0, 0, 0, 0, new Random(5));
        Assert.Empty(Decode(noise, 9600));
    }

    private static List<DecodedMessage> Run(MilStd110AMode mode, string message, HfChannelProfile profile, double snrDb, double offsetHz, int seed)
    {
        var iq = MilStd110AEncoder.Transmit(mode, Stanag4285Encoder.AsciiBits(message), 9600);
        return Decode(Channel(iq, profile, snrDb, offsetHz, seed), 9600);
    }

    private static float[] Channel(float[] iq, HfChannelProfile profile, double snrDb, double offsetHz, int seed, double rate = 9600) =>
        HfChannelSimulator.Apply(iq, rate, profile, HfChannelSimulator.MeanPower(iq), snrDb, offsetHz, (int)(0.43 * rate), (int)(0.5 * rate), new Random(seed));

    private static List<DecodedMessage> Decode(float[] iq, double rate)
    {
        var events = new List<DecodeEvent>();
        using var decoder = new MilStd110ADecoderMode().CreateDecoder(new ChannelContext(7_000_000, rate, "test", events.Add));
        var block = 2 * (int)(rate / 10);
        for (var i = 0; i < iq.Length; i += block)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block, iq.Length - i)), DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return [.. events.OfType<DecodedMessage>()];
    }
}
