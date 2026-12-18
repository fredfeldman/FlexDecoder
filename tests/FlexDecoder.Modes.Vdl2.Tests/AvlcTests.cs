using FlexDecoder.Modes.Vdl2;

namespace FlexDecoder.Modes.Vdl2.Tests;

public class AvlcTests
{
    /// <summary>A downlink received on 136.800 MHz: N986NN (AA531) accepting a CPDLC message, ACARS label H1.</summary>
    internal const string CpdlcWilco =
        "94781AA6B0ECA0E544FFFF0132AECEB938B6CECE15C831B002463132C1C1C1B0B5B33123CD31C22FC2C120D5D3C1C44358C1AEC15431AECEB938B6CECEB6313837B3C4B6B9B0B0C1C4373483E1A67F5A3B";

    [Fact]
    public void Parses_an_acars_downlink_received_on_air()
    {
        var frame = AvlcFrame.TryParse(Convert.FromHexString(CpdlcWilco));

        Assert.NotNull(frame);
        Assert.Equal(new Vdl2Address(1, 0xADC2A7), frame.Source);
        Assert.Equal(new Vdl2Address(5, 0x27AC65), frame.Destination);
        Assert.True(frame.IsDownlink);
        Assert.Equal("I", frame.FrameKind);
        Assert.Equal("I N(S)=2 N(R)=2", frame.ControlName);
        var acars = Assert.IsType<FlexDecoder.Modes.Hfdl.AcarsMessage>(frame.Acars);
        Assert.Equal("N986NN", acars.Tail);
        Assert.Equal("AA0531", acars.FlightId);
        Assert.Equal("H1", acars.Label);
        Assert.Equal("F12A", acars.MessageNumber);
        Assert.True(acars.CrcOk);
        Assert.StartsWith("#M1B", acars.Text);
        Assert.Contains("WILCO", frame.Summary());
    }

    [Fact]
    public void Rejects_a_frame_with_a_bad_fcs()
    {
        var octets = Convert.FromHexString(CpdlcWilco);
        octets[20] ^= 1;
        Assert.Null(AvlcFrame.TryParse(octets));
    }

    [Fact]
    public void Reads_the_frame_inside_a_burst_received_on_air()
    {
        var frames = Vdl2DecoderMode.Frames(Convert.FromHexString(CodingTests.OnAirBurst), 670, out var corrected, out var failed);

        Assert.Equal(0, corrected);
        Assert.Equal(0, failed);
        var frame = Assert.Single(frames);
        Assert.Equal(0xADC2A7u, frame.Source.Address);
        Assert.Equal("N986NN", frame.Acars?.Tail);
    }

    [Theory]
    [InlineData(1, 0xADC2A7, false)]
    [InlineData(4, 0x10A3F1, true)]
    [InlineData(5, 0x27AC65, false)]
    public void Addresses_round_trip(int type, uint address, bool flag)
    {
        var octets = AvlcFrame.WriteAddress(new Vdl2Address(type, address), flag, last: true);
        Assert.Equal(1, octets[3] & 1);
        var (read, readFlag) = AvlcFrame.ReadAddress(octets);
        Assert.Equal(new Vdl2Address(type, address), read);
        Assert.Equal(flag, readFlag);
    }
}
