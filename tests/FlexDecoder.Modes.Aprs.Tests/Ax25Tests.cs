using System.Text;

namespace FlexDecoder.Modes.Aprs.Tests;

public sealed class Ax25Tests
{
    [Fact]
    public void Fcs_matches_the_crc_catalogue_check_value()
    {
        // CRC-16/IBM-SDLC (X-25): check=0x906e for "123456789".
        Assert.Equal(0x906E, Ax25Fcs.Compute("123456789"u8));
        var framed = Ax25Fcs.Append("123456789"u8);
        Assert.Equal([0x6E, 0x90], framed[^2..]); // low octet first
        Assert.True(Ax25Fcs.Check(framed));
        framed[3] ^= 0x10;
        Assert.False(Ax25Fcs.Check(framed));
    }

    [Fact]
    public void Addresses_are_shifted_ascii_with_an_ssid_octet()
    {
        // AX.25 2.2 §3.12: characters shifted one bit left, padded with spaces; SSID octet CRRSSSS0,
        // reserved bits 1, extension bit set on the last octet of the address field.
        var frame = new Ax25Frame(Ax25Address.Parse("NJ7P"), Ax25Address.Parse("N7LEM"), [], 0x03, 0xF0, []);
        var octets = frame.ToOctets();
        Assert.Equal(Encoding.ASCII.GetBytes("NJ7P  ").Select(b => (byte)(b << 1)), octets[..6]);
        Assert.Equal(0x60, octets[6]);
        Assert.Equal(Encoding.ASCII.GetBytes("N7LEM ").Select(b => (byte)(b << 1)), octets[7..13]);
        Assert.Equal(0x61, octets[13]);
        Assert.Equal([0x03, 0xF0], octets[14..]);
    }

    [Fact]
    public void Frames_round_trip_through_octets_and_monitor_text()
    {
        const string text = "N1JCM-9>TRQP7T,WA1PLE-4*,WIDE2-1:`c'wl|+>/`\"4-}_%";
        var frame = Ax25Frame.ParseMonitor(text);
        var back = Assert.IsType<Ax25Frame>(Ax25Frame.TryParse(frame.ToOctets()));
        Assert.Equal(text, back.ToMonitorString());
        Assert.Equal(2, back.Digipeaters.Count);
        Assert.Equal(9, back.Source.Ssid);
        Assert.True(back.Digipeaters[0].HighBit);
        Assert.False(back.Digipeaters[1].HighBit);
        Assert.True(back.IsUi);
        Assert.Equal(Ax25Frame.NoLayer3, back.Pid);
    }

    [Fact]
    public void Monitor_text_shows_unprintables_in_hex()
    {
        var frame = Ax25Frame.Ui("N1YOQ-1", "TRUW5X", ["UNCAN*", "WIDE2-1"], "`c9r\x1c\x1f;#/\"5D}Solar");
        Assert.Equal("N1YOQ-1>TRUW5X,UNCAN*,WIDE2-1:`c9r<0x1c><0x1f>;#/\"5D}Solar", frame.ToMonitorString());
    }

    [Theory]
    [InlineData(new byte[] { 0x9C, 0x94, 0x6E, 0xA0, 0x40, 0x40, 0x60 })] // one address only
    [InlineData(new byte[] { 0x9C, 0x95, 0x6E, 0xA0, 0x40, 0x40, 0x60, 0x9C, 0x6E, 0x98, 0x8A, 0x9A, 0x40, 0x61, 0x03, 0xF0 })] // extension bit inside a call
    [InlineData(new byte[] { 0xC2, 0x94, 0x6E, 0xA0, 0x40, 0x40, 0x60, 0x9C, 0x6E, 0x98, 0x8A, 0x9A, 0x40, 0x61, 0x03, 0xF0 })] // lower case 'a'
    [InlineData(new byte[] { 0x40, 0x9C, 0x6E, 0xA0, 0x40, 0x40, 0x60, 0x9C, 0x6E, 0x98, 0x8A, 0x9A, 0x40, 0x61, 0x03, 0xF0 })] // space before the call
    public void Malformed_address_fields_are_refused(byte[] octets)
    {
        Assert.Null(Ax25Frame.TryParse(octets));
    }

    [Fact]
    public void Hdlc_stuffs_and_unstuffs()
    {
        // Information full of 0xFF and 0x7E: five 1s in a row everywhere, flags inside the data.
        var frame = Ax25Frame.Ui("N0CALL", "APRS", [], "ÿÿ~~~ÿ");
        var withFcs = Ax25Fcs.Append(frame.ToOctets());
        var bits = HdlcEncoder.Encode(withFcs, preambleFlags: 3, closingFlags: 1);

        // No six 1s in a row anywhere between the opening flags and the closing flag.
        var inner = bits.Skip(24).Take(bits.Count - 32).ToList();
        var run = 0;
        foreach (var b in inner)
        {
            run = b ? run + 1 : 0;
            Assert.True(run < 6);
        }

        var decoder = new HdlcDecoder();
        var frames = bits.Select((b, i) => decoder.Add(b, i)).Where(f => f is not null).ToList();
        var got = Assert.Single(frames);
        Assert.Equal(frame.ToOctets(), got!.Octets);
    }

    [Fact]
    public void Hdlc_drops_aborted_and_corrupted_frames_and_shares_flags()
    {
        var a = Ax25Fcs.Append(Ax25Frame.Ui("N0CALL", "APRS", [], ">first").ToOctets());
        var b = Ax25Fcs.Append(Ax25Frame.Ui("N0CALL", "APRS", [], ">second").ToOctets());
        var bitsA = HdlcEncoder.Encode(a, 2, 1);
        var bitsB = HdlcEncoder.Encode(b, 0, 1);

        // Frame A, then B sharing A's closing flag; then a corrupted copy of B; then an aborted one.
        var stream = new List<bool>(bitsA);
        stream.AddRange(bitsB);
        var corrupt = HdlcEncoder.Encode(b, 2, 1);
        corrupt[40] = !corrupt[40];
        stream.AddRange(corrupt);
        var aborted = HdlcEncoder.Encode(b, 2, 0).Take(100).ToList();
        aborted.AddRange(Enumerable.Repeat(true, 15));
        stream.AddRange(aborted);
        stream.AddRange(HdlcEncoder.Encode(a, 2, 1));

        var decoder = new HdlcDecoder();
        var frames = stream.Select((bit, i) => decoder.Add(bit, i)).Where(f => f is not null).Select(f => Encoding.Latin1.GetString(f!.Octets[16..])).ToList();
        Assert.Equal([">first", ">second", ">first"], frames);
        Assert.Equal(1, decoder.BadFrames);
    }

    [Fact]
    public void Nrzi_changes_tone_on_zero()
    {
        Assert.Equal([false, false, true, true, false], HdlcEncoder.Nrzi([false, true, false, true, false], level: true));
    }
}
