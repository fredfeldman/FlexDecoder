using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FlexDecoder.Signal.OpenHpsdr;

namespace FlexDecoder.Signal.Tests;

public sealed class OpenHpsdrTests
{
    private static readonly IPEndPoint Somewhere = new(IPAddress.Parse("192.168.1.30"), OpenHpsdrProtocol.Port);

    [Fact]
    public void A_Hermes_Lite_2_discovery_reply_is_read()
    {
        var reply = new byte[60];
        reply[0] = 0xEF;
        reply[1] = 0xFE;
        reply[2] = 0x02;
        new byte[] { 0x00, 0x1C, 0xC0, 0xA2, 0x13, 0xDD }.CopyTo(reply, 3);
        reply[9] = 73;
        reply[10] = 6;
        reply[0x13] = 4;

        var radio = OpenHpsdrProtocol.ParseDiscoveryReply(reply, Somewhere)!;

        Assert.Equal("00:1C:C0:A2:13:DD", radio.Mac);
        Assert.Equal("Hermes-Lite 2", radio.BoardName);
        Assert.False(radio.Busy);
        Assert.Equal(4, radio.MaxReceivers);
        Assert.Equal(38.4e6, radio.MaxFrequencyHz);
        Assert.Equal("Hermes-Lite 2 at 192.168.1.30 (Protocol 1, firmware 7.3)", radio.Description);

        reply[2] = 0x03;
        reply[10] = 1;
        var busy = OpenHpsdrProtocol.ParseDiscoveryReply(reply, Somewhere)!;
        Assert.True(busy.Busy);
        Assert.Equal("Hermes", busy.BoardName);
        Assert.Equal(55e6, busy.MaxFrequencyHz);

        Assert.Null(OpenHpsdrProtocol.ParseDiscoveryReply(new byte[] { 0xEF, 0xFE, 0x01 }, Somewhere));
    }

    [Fact]
    public void Control_registers_are_encoded_as_protocol_1_lays_them_out()
    {
        Assert.Equal(new byte[] { 0x00, 0x02, 0x00, 0x00, 0x04 | (2 << 3) }, OpenHpsdrProtocol.ConfigControl(192_000, 3));
        Assert.Equal(new byte[] { 0x00, 0x03, 0x00, 0x00, 0x04 }, OpenHpsdrProtocol.ConfigControl(384_000, 1));
        Assert.Equal(new byte[] { 0x06, 0x00, 0x6B, 0xCA, 0x90 }, OpenHpsdrProtocol.FrequencyControl(0x06, 7_064_208));
        Assert.Equal(new byte[] { 0x14, 0, 0, 0, 0x40 | 32 }, OpenHpsdrProtocol.GainControl(true, new OpenHpsdrGain(LnaDb: 20)));
        Assert.Equal(new byte[] { 0x14, 0, 0, 0, 0x40 | 60 }, OpenHpsdrProtocol.GainControl(true, new OpenHpsdrGain(LnaDb: 99)));
        Assert.Equal(new byte[] { 0x14, 0, 0, 0, 0x20 | 12 }, OpenHpsdrProtocol.GainControl(false, new OpenHpsdrGain(AttenuationDb: 12)));
        Assert.Equal(new byte[] { 0x14, 0, 0, 0, 0 }, OpenHpsdrProtocol.GainControl(false, new OpenHpsdrGain(AttenuationDb: 0)));
        Assert.Equal(new byte[] { 0xEF, 0xFE, 0x04, 0x01 }, OpenHpsdrProtocol.StartStop(true)[..4]);
        Assert.Equal(64, OpenHpsdrProtocol.StartStop(false).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenHpsdrProtocol.SpeedBits(250_000));
    }

    [Fact]
    public void Samples_per_frame_follow_the_receiver_count()
    {
        Assert.Equal(63, OpenHpsdrProtocol.SamplesPerFrame(1));
        Assert.Equal(36, OpenHpsdrProtocol.SamplesPerFrame(2));
        Assert.Equal(25, OpenHpsdrProtocol.SamplesPerFrame(3));
        Assert.Equal(19, OpenHpsdrProtocol.SamplesPerFrame(4));
    }

    [Fact]
    public void Iq_packets_unpack_per_receiver()
    {
        var packet = FakeRadio.IqPacket(41, 2, k => [(0.5, -0.25), (-1.0, k / 100.0)], overload: true);

        Assert.True(OpenHpsdrProtocol.IsIqPacket(packet, out var sequence));
        Assert.Equal(41u, sequence);
        var output = new[] { new float[4 * 36], new float[4 * 36] };
        var pairs = OpenHpsdrProtocol.UnpackIq(packet, 2, output, out var overload);

        Assert.Equal(72, pairs);
        Assert.True(overload);
        Assert.Equal(0.5f, output[0][0], 5);
        Assert.Equal(-0.25f, output[0][1], 5);
        Assert.Equal(-1.0f, output[1][0], 5);
        Assert.Equal(0.35f, output[1][2 * 35 + 1], 5);
        // The second frame carries on where the first stopped.
        Assert.Equal(0.36f, output[1][2 * 36 + 1], 5);
    }

    [Fact]
    public void A_host_packet_carries_two_frames_and_no_MOX()
    {
        var packet = new byte[OpenHpsdrProtocol.PacketLength];
        OpenHpsdrProtocol.WriteHostPacket(packet, 7, OpenHpsdrProtocol.ConfigControl(48_000, 1), OpenHpsdrProtocol.FrequencyControl(0x04, 14_074_000));

        Assert.Equal(new byte[] { 0xEF, 0xFE, 0x01, 0x02, 0, 0, 0, 7 }, packet[..8]);
        Assert.Equal(new byte[] { 0x7F, 0x7F, 0x7F }, packet[8..11]);
        Assert.Equal(new byte[] { 0x7F, 0x7F, 0x7F }, packet[520..523]);
        Assert.Equal(0, packet[11] & 1);
        Assert.Equal(0x04, packet[523]);
        Assert.Equal(14_074_000u, BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(524)));
    }

    [Fact]
    public async Task A_radio_is_found_by_asking_its_address()
    {
        using var radio = new FakeRadio();

        var found = await OpenHpsdrDiscovery.QueryAsync(radio.EndPoint, TimeSpan.FromSeconds(2));

        Assert.NotNull(found);
        Assert.Equal("Hermes-Lite 2", found.BoardName);
        Assert.Equal(radio.EndPoint, found.Address);
        Assert.Null(await OpenHpsdrDiscovery.QueryAsync(new IPEndPoint(IPAddress.Loopback, FreePort()), TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task Two_receivers_stream_their_own_IQ_as_two_sources()
    {
        using var radio = new FakeRadio();
        var session = new OpenHpsdrSession(radio.Info, 48_000, [7_074_000, 14_074_000], new OpenHpsdrGain(LnaDb: 10));
        var (rx1, rx2) = (session.Sources[0], session.Sources[1]);

        await rx1.StartAsync();
        await rx2.StartAsync();

        Assert.Equal(SignalSourceState.Running, rx1.State);
        Assert.Equal(SignalSourceState.Running, rx2.State);
        Assert.Equal("Hermes-Lite 2 127.0.0.1 RX2", rx2.Name);
        await radio.WaitForAsync(() => radio.Register(0x00) is not null && radio.Register(0x06) is not null && radio.Register(0x14) is not null);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x04 | (1 << 3) }, radio.Register(0x00));
        Assert.Equal(7_074_000u, BinaryPrimitives.ReadUInt32BigEndian(radio.Register(0x04)));
        Assert.Equal(14_074_000u, BinaryPrimitives.ReadUInt32BigEndian(radio.Register(0x06)));
        Assert.Equal(0x40 | 22, radio.Register(0x14)![3]);
        Assert.False(radio.MoxSeen);

        var b1 = await NextBlockAsync(rx1);
        var b2 = await NextBlockAsync(rx2);
        Assert.Equal(480, b1.SampleCount);
        Assert.Equal(48_000, b1.SampleRate);
        Assert.Equal(7_074_000, b1.CenterFrequencyHz);
        Assert.Equal(14_074_000, b2.CenterFrequencyHz);
        Assert.Equal(0.25f, b1.Samples[0], 4);
        Assert.Equal(0.5f, b2.Samples[0], 4);
        Assert.Equal(-0.125f, b2.Samples[1], 4);

        await rx1.StopAsync();
        Assert.True(session.IsRunning);
        await rx2.StopAsync();
        Assert.False(session.IsRunning);
        await radio.WaitForAsync(() => radio.Stopped);
    }

    [Fact]
    public async Task Retune_and_gain_reach_the_radio()
    {
        using var radio = new FakeRadio();
        var session = new OpenHpsdrSession(radio.Info, 96_000, [10_000_000]);
        var rx = session.Sources[0];
        await rx.StartAsync();

        Assert.True(((ITunableSource)rx).CanRetune);
        Assert.Null(await rx.RetuneAsync(18_100_000));
        session.SetGain(new OpenHpsdrGain(LnaDb: -6));

        await radio.WaitForAsync(() => radio.Register(0x04) is { } f && BinaryPrimitives.ReadUInt32BigEndian(f) == 18_100_000
            && radio.Register(0x14) is [_, _, _, 0x40 | 6]);
        Assert.Equal(18_100_000, rx.CenterFrequencyHz);
        Assert.Contains("outside", await rx.RetuneAsync(50e6));
        await rx.StopAsync();
    }

    [Fact]
    public async Task Missing_packets_are_counted()
    {
        using var radio = new FakeRadio { SkipEvery = 50 };
        var session = new OpenHpsdrSession(radio.Info, 48_000, [7_074_000]);
        var rx = session.Sources[0];
        await rx.StartAsync();

        await radio.WaitForAsync(() => rx.Stats.LostPackets >= 2);
        await rx.StopAsync();
    }

    [Fact]
    public async Task A_radio_that_goes_quiet_faults_every_receiver()
    {
        using var radio = new FakeRadio();
        var session = new OpenHpsdrSession(radio.Info, 48_000, [7_074_000, 10_136_000]);
        await session.Sources[0].StartAsync();
        await session.Sources[1].StartAsync();

        radio.Silent = true;
        await radio.WaitForAsync(() => session.Sources.All(s => s.State == SignalSourceState.Faulted), TimeSpan.FromSeconds(8));

        Assert.Contains("stopped sending", session.Sources[1].StatusMessage);
        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task A_radio_that_never_sends_faults_with_a_reason()
    {
        using var radio = new FakeRadio { Silent = true };
        var session = new OpenHpsdrSession(radio.Info, 48_000, [7_074_000]);

        await session.Sources[0].StartAsync();

        Assert.Equal(SignalSourceState.Faulted, session.Sources[0].State);
        Assert.Contains("sent no samples", session.Sources[0].StatusMessage);
        Assert.False(session.IsRunning);
    }

    [Fact]
    public void Receiver_counts_and_frequencies_are_checked()
    {
        using var radio = new FakeRadio();

        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenHpsdrSession(radio.Info, 48_000, [1e6, 2e6, 3e6, 4e6, 5e6]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenHpsdrSession(radio.Info, 48_000, [50e6]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenHpsdrSession(radio.Info, 44_100, [7e6]));
    }

    private static async Task<SampleBlock> NextBlockAsync(SignalSourceBase source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await source.Samples.ReadAsync(timeout.Token);
    }

    private static int FreePort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>
    /// A Hermes-Lite 2 on loopback: answers discovery, records the control registers it is sent,
    /// and once started sends I/Q in which receiver r's I is (r + 1) / 4 and Q is −r / 8.
    /// </summary>
    private sealed class FakeRadio : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly ConcurrentDictionary<byte, byte[]> _registers = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Thread _listener;
        private volatile IPEndPoint? _host;
        private int _receivers = 1;

        public FakeRadio()
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _socket.ReceiveTimeout = 200;
            EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
            Info = new OpenHpsdrRadioInfo(EndPoint, "00:1C:C0:A2:13:DD", 6, 73, Busy: false, ReportedReceivers: 4);
            _listener = new Thread(Listen) { IsBackground = true };
            _listener.Start();
            _ = Task.Run(SendAsync);
        }

        public IPEndPoint EndPoint { get; }

        public OpenHpsdrRadioInfo Info { get; }

        public bool Silent { get; set; }

        public int SkipEvery { get; init; }

        public bool Stopped { get; private set; }

        public bool MoxSeen { get; private set; }

        /// <summary>C1–C4 last sent to a register (by C0 address), or null.</summary>
        public byte[]? Register(byte address) => _registers.TryGetValue(address, out var value) ? value : null;

        public async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the radio.");
                await Task.Delay(20);
            }
        }

        public static byte[] IqPacket(uint sequence, int receivers, Func<int, (double I, double Q)[]> sample, bool overload = false)
        {
            var packet = new byte[OpenHpsdrProtocol.PacketLength];
            packet[0] = 0xEF;
            packet[1] = 0xFE;
            packet[2] = 0x01;
            packet[3] = 0x06;
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), sequence);
            var perFrame = OpenHpsdrProtocol.SamplesPerFrame(receivers);
            for (var f = 0; f < 2; f++)
            {
                var frame = packet.AsSpan(8 + (f * 512), 512);
                frame[0] = frame[1] = frame[2] = 0x7F;
                frame[4] = overload ? (byte)1 : (byte)0;
                for (var k = 0; k < perFrame; k++)
                {
                    var values = sample((f * perFrame) + k);
                    for (var r = 0; r < receivers; r++)
                    {
                        var at = 8 + (k * ((6 * receivers) + 2)) + (6 * r);
                        Write24(frame[at..], values[r].I);
                        Write24(frame[(at + 3)..], values[r].Q);
                    }
                }
            }

            return packet;
        }

        private static void Write24(Span<byte> to, double value)
        {
            var v = (int)Math.Clamp(Math.Round(value * 8388608), -8388608, 8388607);
            to[0] = (byte)(v >> 16);
            to[1] = (byte)(v >> 8);
            to[2] = (byte)v;
        }

        private void Listen()
        {
            var buffer = new byte[2048];
            while (!_cts.IsCancellationRequested)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try
                {
                    n = _socket.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                var packet = buffer.AsSpan(0, n);
                if (n == 63 && packet[2] == 0x02)
                {
                    var reply = new byte[60];
                    reply[0] = 0xEF;
                    reply[1] = 0xFE;
                    reply[2] = 0x02;
                    reply[9] = 73;
                    reply[10] = 6;
                    reply[0x13] = 4;
                    _socket.SendTo(reply, from);
                }
                else if (n == 64 && packet[2] == 0x04)
                {
                    Stopped = (packet[3] & 1) == 0;
                    _host = Stopped ? null : (IPEndPoint)from;
                }
                else if (n == OpenHpsdrProtocol.PacketLength && packet[3] == 0x02)
                {
                    foreach (var at in new[] { 8, 520 })
                    {
                        var c0 = packet[at + 3];
                        MoxSeen |= (c0 & 1) != 0;
                        var address = (byte)(c0 & 0xFE);
                        _registers[address] = packet.Slice(at + 4, 4).ToArray();
                        if (address == 0)
                        {
                            _receivers = ((packet[at + 7] >> 3) & 0x0F) + 1;
                        }
                    }
                }
            }
        }

        private async Task SendAsync()
        {
            uint sequence = 0;
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(2);
                if (_host is not { } host || Silent)
                {
                    continue;
                }

                var receivers = _receivers;
                for (var burst = 0; burst < 4; burst++)
                {
                    if (SkipEvery > 0 && sequence % (uint)SkipEvery == (uint)SkipEvery - 1)
                    {
                        sequence++;
                    }

                    var packet = IqPacket(sequence++, receivers, _ => [.. Enumerable.Range(0, receivers).Select(r => ((r + 1) / 4.0, -r / 8.0))]);
                    try
                    {
                        _socket.SendTo(packet, host);
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _socket.Dispose();
        }
    }
}
