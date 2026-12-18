using FlexDecoder.Core.Decoding;
using FlexDecoder.Modes.Ft8;

namespace FlexDecoder.Modes.Ft8.Tests;

public sealed class SlotTests
{
    private const double Rate = 12000;

    [Fact]
    public void A_transmission_is_decoded_once_in_its_slot_with_its_time_error()
    {
        var mode = new Ft8DecoderMode(null!, null!);
        var events = new List<DecodeEvent>();
        var context = new ChannelContext(14_074_000, Rate, "test", e => { lock (events) { events.Add(e); } });
        using var decoder = mode.CreateDecoder(context);

        // Start mid-slot at 12:00:07 UTC; the transmission starts 0.3 s late in the 12:00:15 slot,
        // 1000 Hz above the dial (tone 0 at -500 Hz from the channel centre).
        var origin = new DateTimeOffset(2026, 12, 9, 12, 0, 7, TimeSpan.Zero);
        var slot = new DateTimeOffset(2026, 12, 9, 12, 0, 15, TimeSpan.Zero);
        var x = DecoderTests.Slot([("BH8GIS JA3KWJ R-12", -500, -5, (slot - origin).TotalSeconds + 0.5 + 0.3)], 3, seconds: 40);
        const int block = 1200;
        var iq = new float[2 * block];
        for (var i = 0; i + block <= x.Length; i += block)
        {
            for (var k = 0; k < block; k++)
            {
                iq[2 * k] = (float)x[i + k].Real;
                iq[(2 * k) + 1] = (float)x[i + k].Imaginary;
            }

            decoder.Process(iq, origin + TimeSpan.FromSeconds(i / Rate));
        }

        decoder.Flush();
        var messages = events.OfType<DecodedMessage>().ToList();
        var m = Assert.Single(messages);
        Assert.Equal("BH8GIS JA3KWJ R-12", m.Summary);
        Assert.Equal(slot, m.Time);
        Assert.InRange(m.FrequencyHz, 14_075_000 - 3, 14_075_000 + 3);
        var dt = double.Parse(m.Fields.Single(f => f.Key == "DT").Value.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(dt, 0.2, 0.4);
    }

    [Theory]
    [InlineData(-0.04, 1, "+0.0")]
    [InlineData(-0.06, 1, "-0.1")]
    [InlineData(0.04, 1, "+0.0")]
    [InlineData(1.25, 1, "+1.2")]
    [InlineData(-0.4, 0, "+0")]
    [InlineData(-7, 0, "-7")]
    public void Signed_values_never_show_two_signs(double value, int decimals, string expected) =>
        Assert.Equal(expected, Ft8DecoderMode.Signed(value, decimals));

    [Fact]
    public void A_clock_that_is_off_is_reported_once()
    {
        var mode = new Ft8DecoderMode(null!, null!);
        var events = new List<DecodeEvent>();
        var context = new ChannelContext(14_074_000, Rate, "test", events.Add);
        var slot = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 20; i++)
        {
            mode.Report(context, new Ft8Reception(slot.AddSeconds(15 * i), 14_075_000, 1000, 0.9 + (i % 5 * 0.1), -10, "CQ K1ABC FN42", "test"));
        }

        Assert.InRange(mode.ClockOffsetSeconds!.Value, 1.0, 1.2);
        var warning = Assert.Single(events.OfType<DecoderStatus>());
        Assert.Contains("fast", warning.Text);
    }

    [Theory]
    [InlineData("CQ BH8GIS OM20")]
    [InlineData("BH8GIS JA3KWJ PM85")]
    [InlineData("JA3KWJ BH8GIS -02")]
    [InlineData("BH8GIS JA3KWJ R-12")]
    [InlineData("JA3KWJ BH8GIS RR73")]
    [InlineData("BH8GIS JA3KWJ 73")]
    public void A_whole_contact_round_trips(string text) => Assert.Equal(text, Ft8Message.Unpack(Ft8Message.Pack(text)!));

    // A trial decode picks the slots whose transmission (0.5 s to 13.14 s into the slot) it holds best.
    [Theory]
    [InlineData(7.0, 30.0, new[] { 15 })] // the 15 s one whole (49 % and 51 % of its neighbours); the 17 s ring once held none
    [InlineData(3.0, 20.0, new[] { 0 })] // 80 % of the first; 59 % of the second is too little
    [InlineData(7.0, 10.0, new int[0])] // half a transmission at best: nothing to decode
    [InlineData(0.0, 13.5, new[] { 0 })]
    [InlineData(2.0, 30.0, new[] { 0, 15 })] // 88 % of the first and all of the second
    public void A_trial_decode_picks_the_slots_it_holds_best(double startSeconds, double seconds, int[] slots)
    {
        var minute = new DateTimeOffset(2026, 12, 11, 2, 0, 0, TimeSpan.Zero);
        var picked = FtxChannelDecoder.ProbeSlots(minute + TimeSpan.FromSeconds(startSeconds), seconds, FtxProtocol.Ft8);
        Assert.Equal(slots, picked.Select(p => (int)(p.Slot - minute).TotalSeconds));
        Assert.All(picked, p => Assert.True(p.From >= minute + TimeSpan.FromSeconds(startSeconds)));
    }

    [Fact]
    public void A_trial_decode_asks_for_a_slot_and_most_of_a_transmission()
    {
        Assert.Equal(26, new Ft8DecoderMode(null!, null!).ProbeSeconds);
        Assert.Equal(12, new Ft4DecoderMode(null!, null!).ProbeSeconds);
    }
}
