using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Fsk.Dsc;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class DscTests
{
    /// <summary>Distress from 366123450: sinking at 25°30'N 080°15'W, 12:34 UTC, J3E telephony follows.</summary>
    internal static readonly int[] Distress = [112, 36, 61, 23, 45, 0, 105, 12, 53, 0, 80, 15, 12, 34, 109, 127];

    /// <summary>Safety call from coast station 003669995 to 366123450: J3E on 8414.5 kHz, acknowledge.</summary>
    internal static readonly int[] Safety = [120, 36, 61, 23, 45, 0, 108, 0, 36, 69, 99, 50, 109, 126, 8, 41, 45, 8, 41, 45, 117];

    private static List<DscFrame> Receive(float[] iq)
    {
        var receiver = new SyncFskReceiver(NavtexTests.Rate);
        var dsc = new DscReceiver();
        var symbols = new List<FskSymbol>();
        var frames = new List<DscFrame>();
        for (var i = 0; i < iq.Length; i += 800)
        {
            symbols.Clear();
            receiver.Process(iq.AsSpan(i, Math.Min(800, iq.Length - i)), symbols);
            dsc.Add(symbols, frames);
        }

        return frames;
    }

    [Fact]
    public void Distress_alert_is_decoded_with_position_and_nature()
    {
        var frame = Assert.Single(Receive(NavtexTests.Air(DscEncoder.Encode(Distress))));
        Assert.True(frame.EccOk);
        Assert.Equal(0, frame.Errors);

        var call = DscParser.Parse(frame);
        Assert.NotNull(call);
        Assert.True(call.IsDistress);
        Assert.Equal("366123450", call.From);
        Assert.Equal(105, call.Nature);
        Assert.Equal(25.5, call.Position!.Latitude, 6);
        Assert.Equal(-80.25, call.Position.Longitude, 6);
        Assert.Equal("12:34", call.Time);
        Assert.Equal("DISTRESS from 366123450 (USA): Sinking at 25°30'N 080°15'W 12:34 UTC", call.Summary);
    }

    [Fact]
    public void Safety_call_from_a_coast_station_is_decoded()
    {
        var call = DscParser.Parse(Assert.Single(Receive(NavtexTests.Air(DscEncoder.Encode(Safety), centreHz: -45))));

        Assert.NotNull(call);
        Assert.Equal("Safety individual from coast 003669995 (USA) to 366123450 (USA): J3E telephony, RX 8414.5 kHz / TX 8414.5 kHz", call.Summary);
        Assert.Equal(117, call.Eos);
        Assert.True(call.EccOk);
    }

    [Fact]
    public void Every_bit_order_and_polarity_is_found()
    {
        foreach (var order in DscBitOrder.All)
        {
            var frame = Assert.Single(Receive(NavtexTests.Air(DscEncoder.Encode(Distress, order))));
            Assert.Equal(order, frame.Order);
            Assert.True(frame.EccOk);
        }
    }

    [Fact]
    public void Symbols_lost_in_the_dx_copy_come_from_the_rx_copy()
    {
        var bits = DscEncoder.Encode(Safety);

        // Flip a bit in every 4th slot after phasing: DX and RX alternate, so all damage lands in DX copies.
        for (var slot = 12; slot * 10 + 200 < bits.Length - 40; slot += 4)
        {
            bits[200 + (slot * 10) + 3] = !bits[200 + (slot * 10) + 3];
        }

        var frame = Assert.Single(Receive(NavtexTests.Air(bits)));

        Assert.True(frame.EccOk);
        Assert.Equal(0, frame.Errors);
    }

    [Fact]
    public void Noisy_call_is_decoded()
    {
        var frames = Receive(NavtexTests.Air(DscEncoder.Encode(Distress), centreHz: 30, snrDb: 0, seed: 11));

        var frame = Assert.Single(frames);
        Assert.True(frame.EccOk);
    }

    [Fact]
    public void Noise_alone_gives_no_calls()
    {
        var noise = HfChannelSimulator.Apply(new float[(int)(120 * NavtexTests.Rate) * 2], NavtexTests.Rate, HfChannelProfile.Awgn, 1, -100, 0, 0, 0, new Random(12));

        Assert.Empty(Receive(noise));
    }

    [Theory]
    [InlineData("366123450", null, "USA")]
    [InlineData("002320011", "coast", "United Kingdom")]
    [InlineData("023200001", "group", "United Kingdom")]
    [InlineData("111257001", "SAR aircraft", "Norway")]
    [InlineData("970123456", "AIS-SART", null)]
    [InlineData("503000000", null, "Australia")]
    public void Mmsi_kind_and_country(string mmsi, string? kind, string? country)
    {
        Assert.Equal((kind, country), Mmsi.Describe(mmsi));
    }

    [Fact]
    public void Positions_by_quadrant()
    {
        Assert.Equal(new DscPosition(51.5, 1.25), DscParser.Position("0513000115"));
        Assert.Equal(new DscPosition(-33.75, -70.5), DscParser.Position("3334507030"));
        Assert.Null(DscParser.Position("9999999999"));
    }
}

/// <summary>Distress relays and acknowledgements, with the symbols of real calls heard on VHF channel 70.</summary>
public sealed class DscDistressRelayTests
{
    private static DscCall Parse(params int[] symbols) =>
        DscParser.Parse(new DscFrame(symbols, 0, true, default, 0))!;

    [Fact]
    public void A_distress_relay_gives_the_nature_position_and_time()
    {
        var call = Parse(116, 116, 112, 0, 22, 75, 30, 0, 112, 126, 126, 126, 126, 126, 107, 14, 81, 10, 4, 36, 1, 31, 100, 127, 82);

        Assert.Equal("002275300", call.From);
        Assert.Equal(112, call.Telecommand1);
        Assert.Null(call.Telecommand2);
        Assert.Null(call.DistressId);
        Assert.Equal(107, call.Nature);
        Assert.Equal("48°11'N 004°36'W", call.Position?.ToString());
        Assert.Equal("01:31", call.Time);
        Assert.Equal(100, call.SubsequentComms);
    }

    [Fact]
    public void A_distress_acknowledgement_names_the_ship_in_distress()
    {
        var call = Parse(116, 116, 112, 0, 22, 75, 20, 0, 110, 97, 24, 22, 15, 20, 110, 99, 99, 99, 99, 99, 88, 88, 100, 127, 65);

        Assert.Equal("002275200", call.From);
        Assert.Equal("972422152", call.DistressId);
        Assert.Equal(110, call.Nature);
        Assert.Null(call.Position);
        Assert.Null(call.Time);
        Assert.Equal(100, call.SubsequentComms);
    }

    [Fact]
    public void Other_calls_keep_their_second_telecommand_and_channel()
    {
        var call = Parse(116, 116, 110, 0, 23, 20, 1, 40, 100, 126, 90, 0, 16, 90, 0, 16, 127, 85);

        Assert.Equal(126, call.Telecommand2);
        Assert.Equal("RX VHF ch 16 / TX VHF ch 16", call.Frequencies);
    }
}

public sealed class DscPhasingTests
{
    private const int DotBits = 200;

    /// <summary>The distress call as clean soft bits, with these phasing slots (0 is the first DX 125) damaged.</summary>
    private static List<FskSymbol> Damaged(params int[] slots)
    {
        var bits = DscEncoder.Encode(DscTests.Distress, dotBits: DotBits);
        foreach (var slot in slots)
        {
            bits[DotBits + (slot * 10) + 3] ^= true;
        }

        return [.. bits.Select((b, i) => new FskSymbol(b ? 1f : -1f, i * 20L))];
    }

    private static List<DscFrame> Receive(IReadOnlyList<FskSymbol> symbols)
    {
        var frames = new List<DscFrame>();
        new DscReceiver().Add(symbols, frames);
        return frames;
    }

    /// <summary>The first case is the damage in a real urgency call from 002320014 on channel 70.</summary>
    [Theory]
    [InlineData(4, 8)]
    [InlineData(0, 1, 3, 8, 9)]
    [InlineData(0, 1, 2, 3, 4, 5, 6, 7)]
    public void Damaged_phasing_symbols_do_not_lose_the_call(params int[] slots)
    {
        var frame = Assert.Single(Receive(Damaged(slots)));
        Assert.True(frame.EccOk);
        Assert.Equal(0, frame.Errors);
        Assert.Equal("366123450", DscParser.Parse(frame)!.From);
    }

    [Fact]
    public void Damage_does_not_change_the_time_of_the_call()
    {
        var clean = Assert.Single(Receive(Damaged()));
        Assert.Equal(clean.Sample, Assert.Single(Receive(Damaged(0, 1, 3, 8, 9))).Sample);
    }

    [Fact]
    public void Input_that_begins_during_the_phasing_is_decoded()
    {
        // From slot 7 on: RX 108, 125, 107, 125, 106, then 105 and 104 among the format specifiers.
        var frame = Assert.Single(Receive(Damaged(8).Skip(DotBits + 70).ToList()));
        Assert.True(frame.EccOk);
    }

    [Fact]
    public void Random_bits_do_not_look_like_phasing()
    {
        var random = new Random(11);
        var receiver = new DscReceiver();
        receiver.Add([.. Enumerable.Range(0, 1_000_000).Select(i => new FskSymbol(random.Next(2) == 0 ? 1f : -1f, i))], []);
        Assert.Equal(0, receiver.Found);
    }
}

public sealed class DscRecoveryTests
{
    /// <summary>Soft ±1 bits for a call, with symbol 8 (53) wiped out in both its DX and RX copies.</summary>
    private static List<FlexDecoder.Dsp.FskSymbol> Erased()
    {
        var original = DscEncoder.Encode(DscTests.Distress);
        var variant = (int[])DscTests.Distress.Clone();
        variant[8] ^= 127;
        var other = DscEncoder.Encode(variant);
        Assert.Equal(original.Length, other.Length);
        // The ECC changes too: wipe only the first two groups of differences, symbol 8's DX and RX.
        var diffs = Enumerable.Range(0, original.Length).Where(i => original[i] != other[i]).ToList();
        var groupStarts = diffs.Where((d, k) => k == 0 || d - diffs[k - 1] > 10).ToList();
        var wipe = diffs.Where(d => d < groupStarts[2]).ToHashSet();
        return [.. original.Select((b, i) => new FlexDecoder.Dsp.FskSymbol(wipe.Contains(i) ? 0f : b ? 1f : -1f, i * 20L))];
    }

    [Fact]
    public void A_symbol_lost_in_both_copies_is_recovered_from_the_ecc()
    {
        var receiver = new DscReceiver();
        var frames = new List<DscFrame>();

        receiver.Add(Erased(), frames);

        var frame = Assert.Single(frames);
        Assert.True(frame.EccOk);
        Assert.Equal(1, frame.Corrected);
        Assert.Equal("112 112 36 61 23 45 0 105 12 53", string.Join(" ", frame.Symbols.Take(10)));
    }
}
