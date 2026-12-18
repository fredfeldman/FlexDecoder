using System.Text;
using FlexDecoder.Modes.Vdl2;

namespace FlexDecoder.Modes.Vdl2.Tests;

public class CodingTests
{
    /// <summary>
    /// A burst received on 136.800 MHz (L = 670 bits, 84 data octets) that needed no correction:
    /// 84 data octets then its 6 RS parity octets, as sent.
    /// </summary>
    internal const string OnAirBurst =
        "7E94781AA6B0ECA0E544DFF70D907175CEC5B17576AE408E8115308A91090E0E86AD9D8D19698E11BE221C0C523D1D4C3C84" +
        "15EC1A4C15E3EA9C8B63EBEC6C1B8373334B6C9B0B0B1B4C7C866630DCF49DD68E1FC797E166F6E5";

    [Fact]
    public void Scrambler_matches_the_lfsr_and_undoes_itself()
    {
        var bits = new byte[32];
        Vdl2Coding.Scramble(bits);
        Assert.Equal("00010011000110111100010000100101", string.Concat(bits.Select(b => b.ToString())));

        var data = new byte[500];
        new Random(1).NextBytes(data);
        for (var i = 0; i < data.Length; i++)
        {
            data[i] &= 1;
        }

        var copy = (byte[])data.Clone();
        Vdl2Coding.Scramble(copy);
        Assert.NotEqual(data, copy);
        Vdl2Coding.Scramble(copy);
        Assert.Equal(data, copy);
    }

    [Fact]
    public void Crc_is_x25()
    {
        Assert.Equal(0x906E, Hdlc.Crc(Encoding.ASCII.GetBytes("123456789")));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 2)]
    [InlineData(30, 2)]
    [InlineData(31, 4)]
    [InlineData(67, 4)]
    [InlineData(68, 6)]
    [InlineData(249, 6)]
    public void Parity_depends_on_the_last_block_length(int octets, int parity)
    {
        Assert.Equal(parity, Vdl2Coding.ParityFor(octets));
    }

    [Fact]
    public void Long_transmissions_split_into_249_octet_blocks()
    {
        Assert.Equal([249, 249, 5], Vdl2Coding.BlockLengths(503));
        Assert.Equal([6, 6, 2], Vdl2Coding.ParityLengths(503));
        Assert.Equal(503 + 14, Vdl2Coding.TotalOctets(503 * 8));
    }

    [Theory]
    [InlineData(104)]
    [InlineData(670)]
    [InlineData(2029)]
    [InlineData(8191)]
    public void Header_round_trips_with_its_fec(int length)
    {
        var h = Vdl2Coding.WriteHeader(length);
        Assert.Equal(length, Vdl2Coding.ReadHeader(h, out var corrected));
        Assert.Equal(-1, corrected);
    }

    [Fact]
    public void Header_fec_bits_match_the_parity_checks()
    {
        // L = 104 = 0b1101000: length bits (LSB first) 0001011 at header bits 3..19.
        var h = Vdl2Coding.WriteHeader(104);
        Assert.Equal("0000001011000000000001100", string.Concat(h.Select(b => b.ToString())));
    }

    [Fact]
    public void Header_fec_corrects_any_single_bit()
    {
        foreach (var length in new[] { 104, 351, 2031, 5000 })
        {
            for (var bit = 0; bit < Vdl2Coding.HeaderBits; bit++)
            {
                var h = Vdl2Coding.WriteHeader(length);
                h[bit] ^= 1;
                Assert.Equal(length, Vdl2Coding.ReadHeader(h, out var corrected));
                Assert.Equal(bit, corrected);
            }
        }
    }

    [Fact]
    public void Header_rejects_an_implausible_length()
    {
        Assert.Null(Vdl2Coding.ReadHeader(Vdl2Coding.WriteHeader(40))); // shorter than any AVLC frame

        // A corrected header is held to a shorter limit, as long lengths are where noise lands.
        var h = Vdl2Coding.WriteHeader(20_000);
        Assert.Equal(20_000, Vdl2Coding.ReadHeader(h));
        h[10] ^= 1;
        Assert.Null(Vdl2Coding.ReadHeader(h));
    }

    [Fact]
    public void Reed_solomon_accepts_a_codeword_received_on_air()
    {
        var sent = Convert.FromHexString(OnAirBurst);
        var cw = new byte[ReedSolomon.N];
        sent.AsSpan(0, 84).CopyTo(cw);
        sent.AsSpan(84, 6).CopyTo(cw.AsSpan(ReedSolomon.K));
        Assert.All(ReedSolomon.Syndromes(cw), s => Assert.Equal(0, s));
        Assert.Equal(sent.AsSpan(84, 6).ToArray(), ReedSolomon.Encode(cw.AsSpan(0, ReedSolomon.K)));
    }

    [Fact]
    public void Reed_solomon_corrects_three_errors()
    {
        var random = new Random(7);
        for (var trial = 0; trial < 50; trial++)
        {
            var data = new byte[ReedSolomon.K];
            random.NextBytes(data);
            byte[] cw = [.. data, .. ReedSolomon.Encode(data)];
            var bad = (byte[])cw.Clone();
            foreach (var p in Enumerable.Range(0, ReedSolomon.N).OrderBy(_ => random.Next()).Take(3))
            {
                bad[p] ^= (byte)random.Next(1, 256);
            }

            Assert.Equal(3, ReedSolomon.Decode(bad));
            Assert.Equal(cw, bad);
        }
    }

    [Fact]
    public void Reed_solomon_fills_unsent_parity_as_erasures_and_corrects_one_error()
    {
        // A 20-octet last block sends 2 of its 6 parity octets: 4 erasures leave room for 1 error.
        var data = new byte[20];
        new Random(3).NextBytes(data);
        var sent = Vdl2Coding.Protect(data);
        Assert.Equal(22, sent.Length);
        sent[5] ^= 0x5A;
        var fixedData = Vdl2Coding.Correct(sent, data.Length, out var corrected, out var failed);
        Assert.Equal(0, failed);
        Assert.True(corrected >= 1);
        Assert.Equal(data, fixedData);
    }

    [Fact]
    public void Several_blocks_interleave_and_correct()
    {
        var data = new byte[600];
        new Random(5).NextBytes(data);
        var sent = Vdl2Coding.Protect(data);
        Assert.Equal(600 + 6 + 6 + 6, sent.Length);

        // Interleaved: octet 0 of each block, then octet 1 of each…
        Assert.Equal(data[0], sent[0]);
        Assert.Equal(data[249], sent[1]);
        Assert.Equal(data[498], sent[2]);
        Assert.Equal(data[1], sent[3]);

        // A burst of 9 consecutive bad octets is 3 per block: all correctable.
        for (var i = 100; i < 109; i++)
        {
            sent[i] ^= 0xFF;
        }

        Assert.Equal(data, Vdl2Coding.Correct(sent, data.Length, out _, out var failed));
        Assert.Equal(0, failed);
    }

    [Fact]
    public void Hdlc_round_trips_frames_whose_data_looks_like_a_flag()
    {
        // FF FF 01 7E: unstuffed, the octets hold 01111110 more than once.
        byte[] a = [0x94, 0x78, 0x1A, 0xA6, 0xB0, 0xEC, 0xA0, 0xE5, 0x44, 0xFF, 0xFF, 0x01, 0x7E, 0x7E, 0x3F];
        byte[] b = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B];
        var bits = new List<byte>(Hdlc.Encode(a));
        bits.AddRange(Hdlc.Encode(b).Skip(8)); // shared flag
        var frames = Hdlc.Frames(bits.ToArray());
        Assert.Equal(2, frames.Count);
        Assert.Equal(a, frames[0][..^2]);
        Assert.True(Hdlc.CheckFcs(frames[0]));
        Assert.Equal(b, frames[1][..^2]);
        Assert.True(Hdlc.CheckFcs(frames[1]));
    }
}
