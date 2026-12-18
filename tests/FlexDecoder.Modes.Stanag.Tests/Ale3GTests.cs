using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag.Tests;

public class Ale3GTests
{
    private static readonly Ale3GPdu[] AllKinds =
    [
        new Ale3GCall(5, 0, 1201),
        new Ale3GHandshake(Ale3G.LinkId(1201, 5 << 5), 1, 42),
        new Ale3GScanningCall(1777),
        new Ale3GBroadcast(3, 2, 99),
        new Ale3GNotification(640, 1),
        new Ale3GGroupTime(17, 9, 4),
        new Ale3GTimeOffset(5, true, 300),
    ];

    [Theory]
    [InlineData(1, 2, 61)]
    [InlineData(1, 3, 36)]
    [InlineData(2, 1, 4)]
    [InlineData(3, 1, 51)]
    [InlineData(1951, 1, 30)]
    public void Link_id_follows_the_standard_examples(int caller, int responder, int expected) =>
        Assert.Equal(expected, Ale3G.LinkId(caller, responder));

    [Fact]
    public void Walsh_sequences_follow_table_C_VIII()
    {
        string[] table =
        [
            "0000000000000000", "0404040404040404", "0044004400440044", "0440044004400440",
            "0000444400004444", "0404404004044040", "0044440000444400", "0440400404404004",
            "0000000044444444", "0404040440404040", "0044004444004400", "0440044040044004",
            "0000444444440000", "0404404040400404", "0044440044000044", "0440400440040440",
        ];
        for (var v = 0; v < 16; v++)
        {
            Assert.Equal(table[v], string.Concat(Ale3G.Walsh(v)));
        }
    }

    [Fact]
    public void Interleaver_stuffs_rows_and_fetches_columns()
    {
        var order = Ale3G.InterleaverOrder;
        Assert.Equal(Enumerable.Range(0, 52).Select(f => (f % 4 * 13) + (f / 4)), order);
    }

    [Fact]
    public void Tables_have_their_lengths()
    {
        Assert.Equal(256, Ale3G.Guard.Count);
        Assert.Equal(384, Ale3G.Preamble.Count);
        Assert.Equal(256, Ale3G.Pn.Count);
    }

    [Fact]
    public void Every_pdu_round_trips_and_a_flipped_bit_is_caught()
    {
        foreach (var pdu in AllKinds)
        {
            var bits = pdu.Bits();
            Assert.Equal(26, bits.Length);
            Assert.Equal(pdu, Ale3GPdu.Read(bits));
            for (var i = 0; i < 26; i++)
            {
                var bad = bits.ToArray();
                bad[i] ^= 1;
                Assert.NotEqual(pdu, Ale3GPdu.Read(bad));
            }
        }

        Assert.Equal([0, 1, 1, 1, 0], new Ale3GBroadcast(3, 2, 99).Bits()[..5].Select(b => (int)b)); // C.5.2.2: "0, 1, 1, 1, 0"
    }

    [Fact]
    public void Tail_biting_code_decodes_its_own_output()
    {
        foreach (var pdu in AllKinds)
        {
            var coded = Ale3GEncoder.Encode(pdu.Bits());
            var soft = coded.Select(c => c == 0 ? 1f : -1f).ToArray();
            soft[3] = -soft[3];
            soft[20] = -soft[20];
            Assert.Equal(pdu.Bits(), TailBitingViterbi.Decode(soft));
        }
    }

    [Fact]
    public void Decodes_every_kind_of_pdu()
    {
        var bursts = AllKinds.Select((p, i) => (p, i == 0, 0.3)).ToList();
        var result = Decode(Channel(Ale3GEncoder.Transmit(bursts, 9600), HfChannelProfile.Awgn, 25, 0, 1), 9600);
        Assert.Equal(AllKinds.Select(p => string.Concat(p.Bits().Select(b => (char)('0' + b)))), result.Select(m => m.Raw));
        Assert.StartsWith("Call to member 5 from 1201 (member 37, group 17): 3G ARQ packet data", result[0].Summary, StringComparison.Ordinal);
        Assert.Equal("Handshake (link ID " + Ale3G.LinkId(1201, 160) + "): commence traffic setup, channel 42", result[1].Summary);
    }

    [Theory]
    [InlineData(0.0, 40.0, 2)]
    [InlineData(-7.0, -60.0, 3)] // table C-I: 95 % of links at −7 dB
    public void Decodes_in_noise_with_a_carrier_offset(double snrDb, double offsetHz, int seed)
    {
        var pdus = new Ale3GPdu[] { new Ale3GCall(12, 2, 300), new Ale3GHandshake(9, 2, 17) };
        var iq = Ale3GEncoder.Transmit(pdus.Select((p, i) => (p, i == 0, 0.0)), 9600);
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, snrDb, offsetHz, seed), 9600);
        Assert.Equal(pdus.Select(p => string.Concat(p.Bits().Select(b => (char)('0' + b)))), result.Select(m => m.Raw));
    }

    [Fact]
    public void Most_bursts_decode_through_moderate_fading()
    {
        var pdus = Enumerable.Range(0, 20).Select(i => (Ale3GPdu)new Ale3GScanningCall(100 + (37 * i))).ToList();
        var iq = Ale3GEncoder.Transmit(pdus.Select(p => (p, true, 0.4)), 9600);
        var result = Decode(Channel(iq, HfChannelProfile.Moderate, 6, 15, 4), 9600);
        var expected = pdus.Select(p => p.ToString()).ToHashSet();
        var right = result.Count(m => expected.Contains(new Ale3GScanningCall(int.Parse(m.Summary.Split(' ')[3], System.Globalization.CultureInfo.InvariantCulture)).ToString()));
        Assert.True(right >= 17, $"{right} of 20 bursts decoded");
        Assert.Equal(right, result.Count);
    }

    [Fact]
    public void Channel_at_12_kHz_is_resampled()
    {
        var pdu = new Ale3GBroadcast(0, 2, 7);
        var iq = Ale3GEncoder.Transmit([(pdu, true, 0.0)], 12_000);
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 15, 25, 5, 12_000), 12_000);
        Assert.Equal("Broadcast next dwell: analog voice circuit on channel 7", Assert.Single(result).Summary);
    }

    [Fact]
    public void Noise_alone_finds_nothing()
    {
        var silence = new float[2 * 9600 * 60];
        var noise = HfChannelSimulator.Apply(silence, 9600, HfChannelProfile.Awgn, 1, 0, 0, 0, 0, new Random(6));
        Assert.Empty(Decode(noise, 9600));
    }

    private static float[] Channel(float[] iq, HfChannelProfile profile, double snrDb, double offsetHz, int seed, double rate = 9600) =>
        HfChannelSimulator.Apply(iq, rate, profile, HfChannelSimulator.MeanPower(iq), snrDb, offsetHz, (int)(0.37 * rate), (int)(0.5 * rate), new Random(seed));

    private static List<DecodedMessage> Decode(float[] iq, double rate)
    {
        var events = new List<DecodeEvent>();
        using var decoder = new Ale3GDecoderMode().CreateDecoder(new ChannelContext(7_000_000, rate, "test", events.Add));
        var block = 2 * (int)(rate / 10);
        for (var i = 0; i < iq.Length; i += block)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block, iq.Length - i)), DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return [.. events.OfType<DecodedMessage>()];
    }
}
