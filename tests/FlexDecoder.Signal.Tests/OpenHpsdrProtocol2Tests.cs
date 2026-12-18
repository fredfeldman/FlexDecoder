using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using FlexDecoder.Signal.OpenHpsdr;

namespace FlexDecoder.Signal.Tests;

public sealed class OpenHpsdrProtocol2Tests
{
    [Fact]
    public void A_protocol_2_discovery_reply_is_read()
    {
        var reply = new byte[60];
        reply[4] = 0x02;
        new byte[] { 0x00, 0x1C, 0xC0, 0xA2, 0x13, 0xDD }.CopyTo(reply, 5);
        reply[11] = 5;
        reply[12] = 39;
        reply[13] = 21;
        reply[20] = 7;
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.30"), 1024);

        var radio = OpenHpsdrProtocol.ParseDiscoveryReply(reply, from);

        Assert.NotNull(radio);
        Assert.Equal(2, radio.Protocol);
        Assert.Equal("ANAN Orion", radio.BoardName);
        Assert.Equal("00:1C:C0:A2:13:DD", radio.Mac);
        Assert.False(radio.Busy);
        Assert.Equal(2, radio.FirstDdc);
        Assert.Equal(4, radio.MaxReceivers);
        Assert.Contains(1_536_000, radio.SampleRates);
        Assert.Contains("Protocol 2", radio.Description);

        reply[4] = 0x03;
        Assert.True(OpenHpsdrProtocol.ParseDiscoveryReply(reply, from)!.Busy);
        Assert.Null(OpenHpsdrProtocol.ParseDiscoveryReply(OpenHpsdrProtocol2.DiscoveryRequest(), from));
    }

    [Fact]
    public void A_Hermes_class_radio_receives_from_DDC_0()
    {
        var hermes = new OpenHpsdrRadioInfo(new IPEndPoint(IPAddress.Loopback, 1024), "00:00:00:00:00:01", 1, 21, false, Protocol: 2, DdcCount: 4);
        Assert.Equal(0, hermes.FirstDdc);
        Assert.Equal(4, hermes.MaxReceivers);
        Assert.Equal("Hermes", hermes.BoardName);
    }

    [Fact]
    public void Packets_are_laid_out_as_protocol_2_wants()
    {
        Assert.Equal((uint)Math.Round(7_074_000 * 4294967296.0 / 122.88e6), OpenHpsdrProtocol2.PhaseWord(7_074_000));

        var general = OpenHpsdrProtocol2.General(3);
        Assert.Equal(60, general.Length);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(general));
        Assert.Equal(0x08, general[37]);
        Assert.Equal(0x01, general[38]);
        Assert.Equal(0, general[58]);

        var rx = OpenHpsdrProtocol2.ReceiverSpecific(1, 2, 2, 2, 384_000);
        Assert.Equal(1444, rx.Length);
        Assert.Equal(2, rx[4]);
        Assert.Equal(0b1100, rx[7]);
        Assert.Equal(384, BinaryPrimitives.ReadUInt16BigEndian(rx.AsSpan(30)));
        Assert.Equal(24, rx[34]);
        Assert.Equal(384, BinaryPrimitives.ReadUInt16BigEndian(rx.AsSpan(36)));
        Assert.Equal(24, rx[40]);
        Assert.Equal(0, rx[22]);

        var hp = OpenHpsdrProtocol2.HighPriority(9, true, 2, [7_074_000, 14_074_000], 12);
        Assert.Equal(0x01, hp[4]);
        Assert.Equal(OpenHpsdrProtocol2.PhaseWord(7_074_000), BinaryPrimitives.ReadUInt32BigEndian(hp.AsSpan(17)));
        Assert.Equal(OpenHpsdrProtocol2.PhaseWord(14_074_000), BinaryPrimitives.ReadUInt32BigEndian(hp.AsSpan(21)));
        Assert.Equal(OpenHpsdrProtocol2.PhaseWord(7_074_000), BinaryPrimitives.ReadUInt32BigEndian(hp.AsSpan(329)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(hp.AsSpan(9)));
        Assert.Equal(12, hp[1443]);
        Assert.Equal(0x1F, hp[1442]);
        Assert.Equal(0x00, OpenHpsdrProtocol2.HighPriority(10, false, 0, [7e6], 0)[4]);
    }

    [Fact]
    public void Iq_packets_unpack_as_24_bit_big_endian_pairs()
    {
        var packet = FakeRadio2.IqPacket(42, 2, 0.5, -0.25);
        var output = new float[1024];

        Assert.Equal(2, OpenHpsdrProtocol2.UnpackIq(packet, output, out var sequence));
        Assert.Equal(42u, sequence);
        Assert.Equal(0.5f, output[0], 5);
        Assert.Equal(-0.25f, output[1], 5);
        Assert.Equal(-0.25f, output[3], 5);
        Assert.Equal(0, OpenHpsdrProtocol2.UnpackIq(packet.AsSpan(0, 10), output, out _));
    }

    [Fact]
    public async Task A_protocol_2_radio_is_found_by_asking_its_address()
    {
        using var radio = new FakeRadio2();

        var found = await OpenHpsdrDiscovery.QueryAsync(radio.EndPoint, TimeSpan.FromSeconds(2));

        Assert.NotNull(found);
        Assert.Equal(2, found.Protocol);
        Assert.Equal("ANAN Orion MkII", found.BoardName);
    }

    [Fact]
    public async Task Two_receivers_stream_from_their_own_DDCs()
    {
        using var radio = new FakeRadio2();
        var session = new OpenHpsdrSession(radio.Info, 768_000, [7_074_000, 14_074_000], new OpenHpsdrGain(AttenuationDb: 6));
        var (rx1, rx2) = (session.Sources[0], session.Sources[1]);

        await rx1.StartAsync();
        await rx2.StartAsync();

        Assert.Equal(SignalSourceState.Running, rx1.State);
        Assert.Equal(SignalSourceState.Running, rx2.State);
        Assert.True(radio.Running);
        Assert.NotNull(radio.General);
        Assert.Equal(0x08, radio.General[37]);
        Assert.Equal(0b1100, radio.ReceiverSpecific![7]);
        Assert.Equal(768, BinaryPrimitives.ReadUInt16BigEndian(radio.ReceiverSpecific.AsSpan(30)));
        Assert.Equal(OpenHpsdrProtocol2.PhaseWord(14_074_000), BinaryPrimitives.ReadUInt32BigEndian(radio.HighPriority!.AsSpan(21)));
        Assert.Equal(6, radio.HighPriority[1443]);
        Assert.Equal(0, radio.HighPriority[4] & 0x02);

        var b1 = await NextBlockAsync(rx1);
        var b2 = await NextBlockAsync(rx2);
        Assert.Equal(768_000, b1.SampleRate);
        Assert.Equal(7_074_000, b1.CenterFrequencyHz);
        Assert.Equal(0.25f, b1.Samples[0], 4);
        Assert.Equal(0.5f, b2.Samples[0], 4);
        Assert.Equal(-0.125f, b2.Samples[1], 4);

        // The keep-alive keeps the high-priority packet coming.
        var count = radio.HighPriorityCount;
        await radio.WaitForAsync(() => radio.HighPriorityCount >= count + 3);

        await rx1.StopAsync();
        await rx2.StopAsync();
        Assert.False(session.IsRunning);
        await radio.WaitForAsync(() => !radio.Running);
    }

    [Fact]
    public async Task Retune_attenuation_and_overload_go_through_the_high_priority_channel()
    {
        using var radio = new FakeRadio2 { Overload = true };
        var session = new OpenHpsdrSession(radio.Info, 192_000, [10_000_000]);
        var rx = session.Sources[0];
        await rx.StartAsync();

        Assert.Null(await rx.RetuneAsync(50_313_000));
        session.SetGain(new OpenHpsdrGain(AttenuationDb: 20));

        await radio.WaitForAsync(() => radio.HighPriority is { } hp
            && BinaryPrimitives.ReadUInt32BigEndian(hp.AsSpan(17)) == OpenHpsdrProtocol2.PhaseWord(50_313_000) && hp[1443] == 20);
        await radio.WaitForAsync(() => session.AdcOverloads > 0);
        Assert.Contains("outside", await rx.RetuneAsync(70e6));
        await rx.StopAsync();
    }

    [Fact]
    public async Task Missing_packets_are_counted_per_receiver()
    {
        using var radio = new FakeRadio2 { SkipEvery = 10 };
        var session = new OpenHpsdrSession(radio.Info, 192_000, [7_074_000]);
        var rx = session.Sources[0];
        await rx.StartAsync();

        await radio.WaitForAsync(() => rx.Stats.LostPackets >= 2);
        await rx.StopAsync();
    }

    [Fact]
    public void Rates_beyond_protocol_1_need_protocol_2()
    {
        var p1 = new OpenHpsdrRadioInfo(new IPEndPoint(IPAddress.Loopback, 1024), "00:00:00:00:00:01", 6, 73, false, 4);
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenHpsdrSession(p1, 768_000, [7e6]));
    }

    private static async Task<SampleBlock> NextBlockAsync(ISignalSource source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await source.Samples.ReadAsync(timeout.Token);
    }

    /// <summary>
    /// A Protocol 2 Orion MkII on loopback: a socket on each port the protocol uses, from a base
    /// that stands in for 1024. It answers discovery, records the last packet of each kind, and
    /// while the run bit is set sends each enabled DDC's I/Q from its own port (DDC 2: I = 0.25,
    /// Q = −0.5; DDC 3: I = 0.5, Q = −0.125).
    /// </summary>
    private sealed class FakeRadio2 : IDisposable
    {
        private readonly Dictionary<int, Socket> _sockets = [];
        private readonly CancellationTokenSource _cts = new();
        private volatile IPEndPoint? _host;
        private int _basePort;

        public FakeRadio2()
        {
            for (var attempt = 0; _sockets.Count == 0; attempt++)
            {
                _basePort = Random.Shared.Next(20_000, 60_000);
                try
                {
                    foreach (var offset in new[] { 0, 1, 3, 11, 12, 13, 14 })
                    {
                        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveTimeout = 200 };
                        _sockets[offset] = socket;
                        socket.Bind(new IPEndPoint(IPAddress.Loopback, _basePort + offset));
                    }
                }
                catch (SocketException) when (attempt < 20)
                {
                    foreach (var s in _sockets.Values)
                    {
                        s.Dispose();
                    }

                    _sockets.Clear();
                }
            }

            EndPoint = new IPEndPoint(IPAddress.Loopback, _basePort);
            Info = new OpenHpsdrRadioInfo(EndPoint, "00:1C:C0:A2:13:DE", 10, 21, false, Protocol: 2, DdcCount: 7);
            foreach (var offset in new[] { 0, 1, 3 })
            {
                var socket = _sockets[offset];
                new Thread(() => Listen(offset, socket)) { IsBackground = true }.Start();
            }

            _ = Task.Run(SendAsync);
        }

        public IPEndPoint EndPoint { get; }

        public OpenHpsdrRadioInfo Info { get; }

        public bool Overload { get; init; }

        public int SkipEvery { get; init; }

        public byte[]? General { get; private set; }

        public byte[]? ReceiverSpecific { get; private set; }

        public byte[]? HighPriority { get; private set; }

        public int HighPriorityCount;

        public bool Running => HighPriority is { } hp && (hp[4] & 0x01) != 0;

        public async Task WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the radio.");
                await Task.Delay(20);
            }
        }

        public static byte[] IqPacket(uint sequence, int count, double i, double q)
        {
            var packet = new byte[OpenHpsdrProtocol2.IqHeaderLength + (6 * count)];
            BinaryPrimitives.WriteUInt32BigEndian(packet, sequence);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12), 24);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14), (ushort)count);
            for (var k = 0; k < count; k++)
            {
                Write24(packet.AsSpan(16 + (6 * k)), i);
                Write24(packet.AsSpan(19 + (6 * k)), q);
            }

            return packet;
        }

        private static void Write24(Span<byte> b, double value)
        {
            var v = (int)Math.Round(value * 8388608);
            b[0] = (byte)(v >> 16);
            b[1] = (byte)(v >> 8);
            b[2] = (byte)v;
        }

        private void Listen(int offset, Socket socket)
        {
            var buffer = new byte[2048];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            while (!_cts.IsCancellationRequested)
            {
                int length;
                try
                {
                    length = socket.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                var packet = buffer[..length];
                switch (offset)
                {
                    case 0 when length == 60 && packet[4] == 0x02 && packet.AsSpan(5).IndexOfAnyExcept((byte)0) < 0:
                        var reply = new byte[60];
                        reply[4] = 0x02;
                        new byte[] { 0x00, 0x1C, 0xC0, 0xA2, 0x13, 0xDE }.CopyTo(reply, 5);
                        reply[11] = 10;
                        reply[13] = 21;
                        reply[20] = 7;
                        socket.SendTo(reply, from);
                        break;
                    case 0:
                        General = packet;
                        break;
                    case 1:
                        ReceiverSpecific = packet;
                        break;
                    case 3:
                        _host = (IPEndPoint)from;
                        HighPriority = packet;
                        Interlocked.Increment(ref HighPriorityCount);
                        break;
                }
            }
        }

        private async Task SendAsync()
        {
            var sequences = new uint[4];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(2, _cts.Token);
                    if (!Running || _host is not { } host || ReceiverSpecific is not { } rx)
                    {
                        if (Overload && _host is { } h)
                        {
                            _sockets[1].SendTo(new byte[60], h);
                        }

                        continue;
                    }

                    if (Overload)
                    {
                        var status = new byte[60];
                        status[5] = 0x01;
                        _sockets[1].SendTo(status, host);
                    }

                    for (var ddc = 0; ddc < 4; ddc++)
                    {
                        if ((rx[7] & (1 << ddc)) == 0)
                        {
                            continue;
                        }

                        if (SkipEvery > 0 && sequences[ddc] % (uint)SkipEvery == (uint)SkipEvery - 1)
                        {
                            sequences[ddc]++;
                        }

                        var (i, q) = ddc == 3 ? (0.5, -0.125) : (0.25, -0.5);
                        _sockets[11 + ddc].SendTo(IqPacket(sequences[ddc]++, 238, i, q), host);
                    }
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            foreach (var socket in _sockets.Values)
            {
                socket.Dispose();
            }
        }
    }
}
