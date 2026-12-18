using System.Net;
using System.Text;
using FlexDecoder.Signal.Flex;
using FlexDecoder.Signal.Vita;

namespace FlexDecoder.Signal.Tests;

public sealed class VitaAndDiscoveryTests
{
    [Fact]
    public void Parses_all_optional_fields()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var bytes = VitaTestPackets.Build(1, payload, streamId: 0x42000001, classIdHigh: 0x00001C2D, classIdLow: 0x534C02E3,
            integerTimestamp: 1234, fractionalTimestamp: 0x0102030405060708, trailer: 0xABCD0000, packetCount: 7);

        Assert.True(Vita49Packet.TryParse(bytes, out var p));
        Assert.Equal(Vita49PacketType.IfDataWithStreamId, p.Type);
        Assert.Equal(7, p.PacketCount);
        Assert.Equal(0x42000001u, p.StreamId);
        Assert.Equal(0x1C2Du, p.Oui);
        Assert.Equal((ushort)0x534C, p.InformationClassCode);
        Assert.Equal((ushort)0x02E3, p.PacketClassCode);
        Assert.Equal(1234u, p.IntegerTimestamp);
        Assert.Equal(0x0102030405060708ul, p.FractionalTimestamp);
        Assert.Equal(0xABCD0000u, p.Trailer);
        Assert.Equal(payload, p.Payload.ToArray());
    }

    [Fact]
    public void Parses_minimal_packet_without_stream_id()
    {
        var bytes = VitaTestPackets.Build(0, [9, 9, 9, 9]);

        Assert.True(Vita49Packet.TryParse(bytes, out var p));
        Assert.Equal(Vita49PacketType.IfData, p.Type);
        Assert.Null(p.StreamId);
        Assert.Null(p.Oui);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, p.Payload.ToArray());
    }

    [Fact]
    public void Ignores_bytes_after_the_declared_packet_size()
    {
        var bytes = VitaTestPackets.Build(1, [1, 2, 3, 4], streamId: 5);
        byte[] padded = [.. bytes, 0xFF, 0xFF, 0xFF, 0xFF];

        Assert.True(Vita49Packet.TryParse(padded, out var p));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, p.Payload.ToArray());
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x10, 0x00, 0x00, 0x05 })] // claims 5 words, has 1
    [InlineData(new byte[] { 0x10, 0x00, 0x00, 0x01 })] // type 1 needs a stream ID word
    [InlineData(new byte[] { 0xF0, 0x00, 0x00, 0x01 })] // unknown packet type
    public void Rejects_malformed_packets(byte[] bytes)
    {
        Assert.False(Vita49Packet.TryParse(bytes, out _));
    }

    [Fact]
    public void Parses_FlexRadio_discovery_packet()
    {
        var text = "model=FLEX-6600 serial=1234-5678-9012 version=3.4.23.12345 name=Shack_Radio callsign=N0CALL ip=192.168.1.50 port=4992";
        var bytes = VitaTestPackets.Build(3, Encoding.ASCII.GetBytes(text), streamId: 0x800,
            classIdHigh: 0x00001C2D, classIdLow: FlexRadioInfo.DiscoveryClassIdLow);

        Assert.True(FlexRadioInfo.TryParseDiscovery(bytes, IPAddress.Parse("10.0.0.1"), out var info));
        Assert.NotNull(info);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), info.Address);
        Assert.Equal(4992, info.ApiPort);
        Assert.Equal("FLEX-6600", info.Model);
        Assert.Equal("1234-5678-9012", info.Serial);
        Assert.Equal("3.4.23.12345", info.Version);
        Assert.Equal("Shack Radio", info.Name);
        Assert.Equal("N0CALL", info.Callsign);
        Assert.Equal("Shack Radio (FLEX-6600)", info.DisplayName);
    }

    [Fact]
    public void Discovery_falls_back_to_sender_address_and_default_port()
    {
        var bytes = VitaTestPackets.Build(3, Encoding.ASCII.GetBytes("model=FLEX-8400 serial=1"), streamId: 0x800,
            classIdHigh: 0x00001C2D, classIdLow: FlexRadioInfo.DiscoveryClassIdLow);

        Assert.True(FlexRadioInfo.TryParseDiscovery(bytes, IPAddress.Parse("10.0.0.7"), out var info));
        Assert.Equal(IPAddress.Parse("10.0.0.7"), info!.Address);
        Assert.Equal(FlexRadioInfo.DefaultApiPort, info.ApiPort);
    }

    [Fact]
    public void Non_discovery_packets_are_not_radios()
    {
        var iq = VitaTestPackets.Build(1, new byte[16], streamId: 0x40000000, classIdHigh: 0x00001C2D, classIdLow: 0x534C02E3);

        Assert.False(FlexRadioInfo.TryParseDiscovery(iq, IPAddress.Loopback, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Payload_decoder_detects_float_byte_order(bool bigEndian)
    {
        var decoder = new IqPayloadDecoder();
        var tone = VitaTestPackets.Tone(64, 0.05);
        var payload = VitaTestPackets.Floats(tone, bigEndian);

        float[]? decoded = null;
        for (var i = 0; i < 5 && decoded is null; i++)
        {
            decoded = decoder.Decode(payload);
        }

        Assert.Equal(bigEndian ? FloatByteOrder.BigEndian : FloatByteOrder.LittleEndian, decoder.ByteOrder);
        Assert.NotNull(decoded);
        Assert.Equal(tone, decoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Payload_decoder_detects_byte_order_of_int16_scale_floats(bool bigEndian)
    {
        // What a FLEX-8400 actually sends: whole numbers on an int16 scale, stored as float32.
        float[] values = [0, 32, 96, 48, 48, -48, -48, 64, 1200, -3000, 17, -5];
        var decoder = new IqPayloadDecoder();
        var payload = VitaTestPackets.Floats(values, bigEndian);

        float[]? decoded = null;
        for (var i = 0; i < 5 && decoded is null; i++)
        {
            decoded = decoder.Decode(payload);
        }

        Assert.Equal(bigEndian ? FloatByteOrder.BigEndian : FloatByteOrder.LittleEndian, decoder.ByteOrder);
        Assert.Equal(values, decoded);
    }

    [Fact]
    public void Payload_decoder_waits_through_silence()
    {
        var decoder = new IqPayloadDecoder();

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(decoder.Decode(new byte[64]));
        }

        Assert.Equal(FloatByteOrder.Unknown, decoder.ByteOrder);
    }

    [Fact]
    public void Payload_decoder_with_known_order_decodes_immediately()
    {
        var decoder = new IqPayloadDecoder(FloatByteOrder.LittleEndian);

        Assert.Equal(new[] { 0.25f, -0.5f }, decoder.Decode(VitaTestPackets.Floats([0.25f, -0.5f], bigEndian: false)));
    }
}
