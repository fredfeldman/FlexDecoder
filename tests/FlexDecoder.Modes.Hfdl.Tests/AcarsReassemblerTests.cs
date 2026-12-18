using FlexDecoder.Modes.Hfdl;

namespace FlexDecoder.Modes.Hfdl.Tests;

public class AcarsReassemblerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    private static AcarsMessage Down(string number, char block, string text, bool final, string label = "H1", string reg = ".N12345") =>
        new('2', reg, '!', label, block, number, "AB1234", text, true, final);

    private static AcarsMessage Up(char block, string text, bool final, string label = "H1", string reg = ".N12345") =>
        new('2', reg, '!', label, block, null, null, text, true, final);

    [Fact]
    public void Single_block_passes_through_unchanged()
    {
        var r = new AcarsReassembler();
        var b = Down("M01A", '1', "hello", true);
        Assert.Same(b, r.Add(b, T0));
        Assert.True(b.IsComplete);
    }

    [Fact]
    public void Downlink_blocks_join_in_sequence_order()
    {
        var r = new AcarsReassembler();
        var first = r.Add(Down("M02A", '1', "one ", false), T0);
        Assert.False(first.IsComplete);
        r.Add(Down("M02B", '2', "two ", false), T0.AddSeconds(5));
        var whole = r.Add(Down("M02C", '3', "three", true), T0.AddSeconds(10));

        Assert.Equal("one two three", whole.Text);
        Assert.Equal(3, whole.Blocks);
        Assert.True(whole.IsComplete);
        Assert.Equal(0, r.PendingCount);
    }

    [Fact]
    public void Out_of_order_downlink_blocks_are_sorted()
    {
        var r = new AcarsReassembler();
        r.Add(Down("M03B", '2', "two ", false), T0);
        r.Add(Down("M03A", '1', "one ", false), T0);
        var whole = r.Add(Down("M03C", '3', "three", true), T0);
        Assert.Equal("one two three", whole.Text);
        Assert.False(whole.EarlierBlocksMissing);
    }

    [Fact]
    public void Repeated_block_replaces_the_earlier_copy()
    {
        var r = new AcarsReassembler();
        r.Add(Down("M04A", '1', "one ", false), T0);
        r.Add(Down("M04A", '1', "one ", false), T0.AddSeconds(30));
        var whole = r.Add(Down("M04B", '2', "two", true), T0.AddSeconds(40));
        Assert.Equal("one two", whole.Text);
        Assert.Equal(2, whole.Blocks);
    }

    [Fact]
    public void Missing_middle_block_is_flagged()
    {
        var r = new AcarsReassembler();
        r.Add(Down("M05A", '1', "one ", false), T0);
        var whole = r.Add(Down("M05C", '3', "three", true), T0);
        Assert.True(whole.EarlierBlocksMissing);
        Assert.False(whole.IsComplete);
        Assert.Null(whole.DecodeApplication());
    }

    [Fact]
    public void Final_block_without_its_start_is_flagged()
    {
        var r = new AcarsReassembler();
        var b = r.Add(Down("M06B", '2', "tail", true), T0);
        Assert.True(b.EarlierBlocksMissing);
        Assert.Equal("tail", b.Text);
    }

    [Fact]
    public void Messages_with_different_numbers_or_aircraft_do_not_mix()
    {
        var r = new AcarsReassembler();
        r.Add(Down("M07A", '1', "seven ", false), T0);
        r.Add(Down("M08A", '1', "eight ", false), T0);
        r.Add(Down("M07A", '1', "other ", false, reg: ".N99999"), T0);
        Assert.Equal("eight end", r.Add(Down("M08B", '2', "end", true), T0).Text);
        Assert.Equal("seven end", r.Add(Down("M07B", '2', "end", true), T0).Text);
        Assert.Equal("other end", r.Add(Down("M07B", '2', "end", true, reg: ".N99999"), T0).Text);
    }

    [Fact]
    public void New_first_block_drops_an_unfinished_message()
    {
        var r = new AcarsReassembler();
        r.Add(Down("M09A", '1', "stale ", false), T0);
        r.Add(Down("M09A", '1', "fresh ", false), T0.AddSeconds(5));
        Assert.Equal("fresh end", r.Add(Down("M09B", '2', "end", true), T0.AddSeconds(6)).Text);
    }

    [Fact]
    public void Unfinished_message_expires()
    {
        var r = new AcarsReassembler(TimeSpan.FromMinutes(1));
        r.Add(Down("M10A", '1', "one ", false), T0);
        var b = r.Add(Down("M10B", '2', "two", true), T0.AddMinutes(2));
        Assert.True(b.EarlierBlocksMissing);
        Assert.Equal(0, r.PendingCount);
    }

    [Fact]
    public void Uplink_blocks_join_in_arrival_order()
    {
        var r = new AcarsReassembler();
        r.Add(Up('A', "part one ", false), T0);
        r.Add(Up('B', "part two ", false), T0);
        r.Add(Up('B', "part two ", false), T0); // repeated
        var whole = r.Add(Up('C', "end", true), T0);
        Assert.Equal("part one part two end", whole.Text);
        Assert.Equal(3, whole.Blocks);
        Assert.True(whole.IsComplete);
    }

    [Fact]
    public void Repeats_after_completion_do_not_start_a_new_message()
    {
        var r = new AcarsReassembler();
        r.Add(Up('A', "one ", false), T0);
        var whole = r.Add(Up('B', "two", true), T0);

        Assert.Equal(Up('A', "one ", false), r.Add(Up('A', "one ", false), T0.AddSeconds(20)));
        Assert.Same(whole, r.Add(Up('B', "two", true), T0.AddSeconds(21)));
        Assert.Equal(0, r.PendingCount);
        Assert.Same(whole.Text, whole.Text);
        Assert.Equal("next", r.Add(Up('C', "next", true), T0.AddSeconds(30)).Text);
    }

    [Fact]
    public void Bad_crc_blocks_are_ignored()
    {
        var r = new AcarsReassembler();
        var bad = Down("M11A", '1', "x", false) with { CrcOk = false };
        Assert.Same(bad, r.Add(bad, T0));
        Assert.Equal(0, r.PendingCount);
    }

    [Fact]
    public void Cpdlc_split_over_two_blocks_decodes_once_joined()
    {
        const string text = "/BNECAYA.AT1.VH-OYXA10C6A8C3D9F039A55F9918031B14224C9F063411AA68F320A4F491F0545A10DD1F4A0772440B0E1";
        var r = new AcarsReassembler();
        var first = r.Add(Down("M12A", '1', text[..60], false, label: "BA"), T0);
        Assert.Null(first.DecodeApplication());
        var whole = r.Add(Down("M12B", '2', text[60..], true, label: "BA"), T0);
        Assert.Equal(text, whole.Text);
        Assert.NotNull(whole.DecodeApplication()?.Cpdlc?.Position);
    }

    [Fact]
    public void An_abandoned_uplink_is_not_joined_to_the_next()
    {
        var r = new AcarsReassembler();
        r.Add(Up('A', "old ", false), T0); // its end was never heard

        r.Add(Up('A', "new ", false), T0.AddSeconds(30));
        var whole = r.Add(Up('B', "end", true), T0.AddSeconds(30));

        Assert.Equal("new end", whole.Text);
        Assert.Equal(2, whole.Blocks);
    }

    [Fact]
    public void An_uplink_after_a_long_pause_starts_afresh()
    {
        var r = new AcarsReassembler();
        r.Add(Up('A', "old ", false), T0);

        r.Add(Up('B', "new ", false), T0.AddMinutes(3));
        var whole = r.Add(Up('C', "end", true), T0.AddMinutes(3));

        Assert.Equal("new end", whole.Text);
    }
}
