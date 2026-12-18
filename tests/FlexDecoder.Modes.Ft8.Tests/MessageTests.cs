using FlexDecoder.Modes.Ft8;

namespace FlexDecoder.Modes.Ft8.Tests;

public sealed class MessageTests
{
    [Theory]
    [InlineData("CQ K1ABC FN42")]
    [InlineData("K1ABC W9XYZ EN37")]
    [InlineData("W9XYZ K1ABC -11")]
    [InlineData("K1ABC W9XYZ R-09")]
    [InlineData("W9XYZ K1ABC RRR")]
    [InlineData("K1ABC W9XYZ RR73")]
    [InlineData("W9XYZ K1ABC 73")]
    [InlineData("CQ DX G4ABC IO91")]
    [InlineData("CQ 290 K1ABC FN42")]
    [InlineData("K1ABC W9XYZ R EN37")]
    [InlineData("QRZ K1ABC FN42")]
    [InlineData("K1ABC/R W9XYZ EN37")]
    [InlineData("G4ABC/P PA9XYZ JO22")]
    [InlineData("CQ 3DA0XYZ KG53")]
    [InlineData("TNX BOB 73 GL")]
    [InlineData("K1ABC W9XYZ +05")]
    public void Messages_round_trip(string text)
    {
        var bits = Ft8Message.Pack(text);
        Assert.NotNull(bits);
        Assert.Equal(77, bits.Length);
        Assert.Equal(text, Ft8Message.Unpack(bits));
    }

    [Fact]
    public void A_nonstandard_call_is_sent_whole_and_the_other_by_hash()
    {
        var hashes = new CallsignHashes();
        hashes.Save("K1ABC");
        var bits = Ft8Message.Pack("CQ PJ4/K1ABC");
        Assert.NotNull(bits);
        Assert.Equal("CQ PJ4/K1ABC", Ft8Message.Unpack(bits, hashes));
    }

    [Fact]
    public void A_hashed_call_heard_before_is_shown()
    {
        var hashes = new CallsignHashes();
        hashes.Save("PJ4/K1ABC");
        var bits = Ft8Message.Pack("W9XYZ PJ4/K1ABC -10", hashes)!;
        Assert.Equal("W9XYZ <PJ4/K1ABC> -10", Ft8Message.Unpack(bits, hashes));
        Assert.Equal("W9XYZ <...> -10", Ft8Message.Unpack(bits));
    }

    [Fact]
    public void Crc_is_checked()
    {
        var a91 = Ft8Codec.AddCrc(Ft8Message.Pack("CQ K1ABC FN42")!);
        Assert.True(Ft8Codec.CrcOk(a91));
        a91[10] = !a91[10];
        Assert.False(Ft8Codec.CrcOk(a91));
    }

    [Fact]
    public void Tones_have_the_costas_arrays_and_ldpc_undoes_bit_errors()
    {
        var msg = Ft8Message.Pack("K1ABC W9XYZ EN37")!;
        var tones = Ft8Codec.Tones(msg);
        Assert.Equal(79, tones.Length);
        Assert.Equal([3, 1, 4, 0, 6, 5, 2], tones[..7]);
        Assert.Equal([3, 1, 4, 0, 6, 5, 2], tones[36..43]);
        Assert.Equal([3, 1, 4, 0, 6, 5, 2], tones[72..]);

        var cw = Ft8Codec.Encode174(Ft8Codec.AddCrc(msg));
        var random = new Random(1);
        var llr = cw.Select(b => (b ? 2f : -2f) + (float)(1.6 * Gauss(random))).ToArray();
        var decoded = new bool[174];
        Assert.Equal(0, Ft8Codec.DecodeLdpc(llr, decoded));
        Assert.Equal(cw, decoded);
    }

    internal static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());
}
