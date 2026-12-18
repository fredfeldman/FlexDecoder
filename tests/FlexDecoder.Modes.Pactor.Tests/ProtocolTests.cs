using System.Text;

namespace FlexDecoder.Modes.Pactor.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void Huffman_table_is_a_complete_prefix_code_for_all_of_ascii()
    {
        var codes = PactorHuffman.Codes;
        Assert.Equal(128, codes.Count);
        Assert.Equal(128, codes.Distinct().Count());
        Assert.All(codes, c => Assert.InRange(c.Length, 2, 15));
        Assert.Equal(1.0, codes.Sum(c => Math.Pow(2, -c.Length)), 12);
        for (var i = 0; i < codes.Count; i++)
        {
            for (var j = 0; j < codes.Count; j++)
            {
                Assert.False(i != j && codes[j].StartsWith(codes[i], StringComparison.Ordinal), $"{i} is a prefix of {j}");
            }
        }
    }

    [Theory]
    [InlineData(' ', "10")]
    [InlineData('e', "011")]
    [InlineData('n', "0101")]
    [InlineData('t', "00000")]
    [InlineData('\r', "001100")]
    [InlineData('\n', "001101")]
    [InlineData('0', "11000111")]
    [InlineData('p', "11000010")]
    [InlineData('[', "001010001101000")]
    [InlineData('\x1E', "111100001111000")]
    public void Huffman_codes_are_the_published_ones(char c, string code) => Assert.Equal(code, PactorHuffman.Encode((byte)c));

    [Fact]
    public void Every_character_survives_huffman_coding()
    {
        var all = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        var bits = string.Concat(all.Select(PactorHuffman.Encode)).Select(c => c == '1').ToArray();
        Assert.Equal(all, PactorHuffman.Decode(bits));
    }

    // Check values of the CRC-16 family on x^16+x^12+x^5+1 for "123456789".
    [Theory]
    [InlineData(0xFFFF, true, 0xFFFF, 0x906E)] // X.25 / HDLC
    [InlineData(0x0000, true, 0x0000, 0x2189)] // KERMIT
    [InlineData(0x0000, false, 0x0000, 0x31C3)] // XMODEM
    [InlineData(0xFFFF, false, 0x0000, 0x29B1)] // CCITT-FALSE
    public void Crc_variants_give_the_standard_check_values(int init, bool reflected, int xorOut, int check) =>
        Assert.Equal(check, new PactorCrc((ushort)init, reflected, (ushort)xorOut, true).Compute(Encoding.ASCII.GetBytes("123456789")));

    [Fact]
    public void Every_crc_variant_is_tried_and_none_accepts_an_inverted_packet()
    {
        Assert.Equal(16, PactorCrc.All.Distinct().Count());
        Assert.Equal(PactorCrc.Default, PactorCrc.All[0]);
        var random = new Random(4);
        foreach (var crc in PactorCrc.All)
        {
            foreach (var baud in new[] { 100, 200 })
            {
                var data = new byte[PactorProtocol.DataBytes(baud)];
                random.NextBytes(data);
                var frame = PactorEncoder.DataPacket(baud, 0xAA, data, new PactorStatus(1, PactorDataFormat.Huffman, false, false, 0), crc);
                Assert.Equal(PactorProtocol.PacketBits(baud), frame.Length * 8);
                Assert.True(crc.Check(frame.AsSpan(1)));
                Assert.False(crc.Check(frame.Select(b => (byte)~b).ToArray().AsSpan(1)));
            }
        }
    }

    [Fact]
    public void Packets_last_960_ms_at_either_speed() =>
        Assert.All(new[] { 100, 200 }, baud => Assert.Equal(PactorProtocol.PacketSeconds, PactorProtocol.PacketBits(baud) / (double)baud, 9));

    [Fact]
    public void Status_byte_round_trips()
    {
        var s = new PactorStatus(3, PactorDataFormat.Huffman, true, true, 0);
        Assert.Equal(0b1100_0111, s.ToByte());
        Assert.Equal(s, PactorStatus.FromByte(s.ToByte()));
        Assert.True(s.Plausible);
        Assert.False(PactorStatus.FromByte(0x10).Plausible);
        Assert.False(PactorStatus.FromByte(0x08).Plausible);
    }

    [Fact]
    public void Control_signals_are_8_bits_apart_and_in_bit_reversed_pairs()
    {
        var cs = PactorProtocol.ControlSignals;
        for (var i = 0; i < 4; i++)
        {
            for (var j = i + 1; j < 4; j++)
            {
                Assert.Equal(8, int.PopCount(cs[i] ^ cs[j]));
            }
        }

        static int Reverse(int v) => Enumerable.Range(0, 12).Sum(k => ((v >> k) & 1) << (11 - k));
        Assert.Equal(cs[1], Reverse(cs[0]));
        Assert.Equal(cs[3], Reverse(cs[2]));

        // Either polarity: every pattern stays at least 3 bits from every other, so one wrong bit is safe.
        var forms = cs.SelectMany(c => new[] { c, ~c & 0xFFF }).ToArray();
        for (var i = 0; i < forms.Length; i++)
        {
            for (var j = i + 1; j < forms.Length; j++)
            {
                Assert.True(int.PopCount(forms[i] ^ forms[j]) >= 3);
            }
        }
    }

    [Theory]
    [InlineData(PactorDataFormat.Huffman, 100)]
    [InlineData(PactorDataFormat.Huffman, 200)]
    [InlineData(PactorDataFormat.Ascii, 100)]
    [InlineData(PactorDataFormat.Ascii, 200)]
    public void Text_fills_packets_whole_and_reads_back(PactorDataFormat format, int baud)
    {
        const string text = "The quick brown fox jumps over the lazy dog 0123456789.\r\n";
        var read = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            var (data, taken) = PactorEncoder.Fill(baud, format, text, position);
            Assert.True(taken > 0);
            Assert.Equal(PactorProtocol.DataBytes(baud), data.Length);
            read.Append(PactorText.Decode(data, format));
            position += taken;
        }

        Assert.Equal(text, read.ToString());
    }

    [Theory]
    [InlineData(new byte[] { 0x44, 0x4C, 0x30, 0x41, 0x42, 0x43, 0x0F, 0x0F }, "DL0ABC")]
    [InlineData(new byte[] { 0x44, 0x4C, 0x30, 0x41, 0x42, 0x43, 0x44, 0x45 }, "DL0ABCDE")]
    [InlineData(new byte[] { 0x44, 0x4C, 0x0F, 0x41, 0x0F, 0x0F, 0x0F, 0x0F }, null)]
    [InlineData(new byte[] { 0x64, 0x6C, 0x30, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F }, null)]
    [InlineData(new byte[] { 0x44, 0x4C, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F }, null)]
    public void Addresses_read_as_callsigns_only_when_well_formed(byte[] address, string? callsign) =>
        Assert.Equal(callsign, PactorReceiver.Callsign(address));
}
