using System.Net;
using System.Text;
using FlexDecoder.Signal.Flex;
using FlexDecoder.Signal.Vita;

namespace FlexDecoder.Signal.Tests;

/// <summary>
/// Packets captured from a real FLEX-8400 (firmware 4.2.20) on 2026-12-08. The radio's serial number,
/// licence ID, nickname, callsign and address are replaced with made-up ones.
/// </summary>
public sealed class RealFlexPacketTests
{
    // Header as received on UDP 4992: extension data with stream ID, class ID present,
    // integer (UTC) and fractional timestamps, packet count 5, 155 words.
    private static readonly byte[] DiscoveryHeader =
    [
        0x38, 0x55, 0x00, 0x9B, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x1C, 0x2D, 0x53, 0x4C, 0xFF, 0xFF,
        0x6B, 0x18, 0x10, 0x7F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private const string DiscoveryText =
        "discovery_protocol_version=3.1.0.4 model=FLEX-8400 serial=1234-5678-9012-3456 version=4.2.20.41343 " +
        "nickname=Test callsign=N0CALL ip=192.168.1.50 port=4992 status=Available inuse_ip= inuse_host= " +
        "max_licensed_version=v3 radio_license_id=00-1C-2D-00-00-00 fpc_mac= wan_connected=1 licensed_clients=2 " +
        "available_clients=2 max_panadapters=2 available_panadapters=2 max_slices=2 available_slices=2 gui_client_ips= " +
        "gui_client_hosts= gui_client_programs= gui_client_stations= gui_client_handles= min_software_version=3.8.0.0 " +
        "external_port_link=1 license_is_unknown=0 is_system_model=0 turf_region=USA";

    private static byte[] DiscoveryDatagram()
    {
        var bytes = new byte[155 * 4];
        DiscoveryHeader.CopyTo(bytes, 0);
        Encoding.ASCII.GetBytes(DiscoveryText).CopyTo(bytes, DiscoveryHeader.Length);
        return bytes; // NUL-padded to the declared size, as the radio sends it
    }

    [Fact]
    public void Real_discovery_header_parses()
    {
        Assert.True(Vita49Packet.TryParse(DiscoveryDatagram(), out var p));
        Assert.Equal(Vita49PacketType.ExtensionDataWithStreamId, p.Type);
        Assert.Equal(5, p.PacketCount);
        Assert.Equal(0x800u, p.StreamId);
        Assert.Equal(0x1C2Du, p.Oui);
        Assert.Equal(FlexRadioInfo.DiscoveryClassIdLow, p.ClassIdLow);
        Assert.Equal(0x6B18107Fu, p.IntegerTimestamp);
        Assert.Equal(0ul, p.FractionalTimestamp);
        Assert.Equal(155 * 4 - 28, p.Payload.Length);
    }

    [Fact]
    public void Real_discovery_packet_gives_radio_details()
    {
        Assert.True(FlexRadioInfo.TryParseDiscovery(DiscoveryDatagram(), IPAddress.Parse("192.168.1.50"), out var info));
        Assert.Equal("FLEX-8400", info!.Model);
        Assert.Equal("1234-5678-9012-3456", info.Serial);
        Assert.Equal("4.2.20.41343", info.Version);
        Assert.Equal("Test", info.Name);
        Assert.Equal("N0CALL", info.Callsign);
        Assert.Equal(IPAddress.Parse("192.168.1.50"), info.Address);
        Assert.Equal(4992, info.ApiPort);
        Assert.Equal("Available", info.Fields["status"]);
        Assert.Equal(string.Empty, info.Fields["gui_client_ips"]);
    }
}
