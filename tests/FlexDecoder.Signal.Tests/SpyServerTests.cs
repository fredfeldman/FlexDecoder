using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FlexDecoder.Signal.SpyServer;

namespace FlexDecoder.Signal.Tests;

public sealed class SpyServerTests
{
    private static readonly SpyServerDeviceInfo HfPlus = new(2, 0x3B52AB5D, 768_000, 660_000, 9, 1, 8, 0, 31_000_000, 16, 1, 0);

    [Fact]
    public void Commands_are_laid_out_as_the_protocol_wants()
    {
        var hello = SpyServerProtocol.Hello("FlexDecoder");
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(hello));
        Assert.Equal(4u + 11, BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(4)));
        Assert.Equal(SpyServerProtocol.ProtocolVersion, BinaryPrimitives.ReadUInt32LittleEndian(hello.AsSpan(8)));
        Assert.Equal("FlexDecoder"u8.ToArray(), hello[12..]);

        var set = SpyServerProtocol.SetSetting(SpyServerProtocol.SettingIqFrequency, 7_074_000);
        Assert.Equal(new byte[] { 2, 0, 0, 0, 8, 0, 0, 0, 101, 0, 0, 0 }, set[..12]);
        Assert.Equal(7_074_000u, BinaryPrimitives.ReadUInt32LittleEndian(set.AsSpan(12)));
        Assert.Equal(0x020006A4u, SpyServerProtocol.ProtocolVersion);
    }

    [Fact]
    public void Rates_halve_from_the_devices_and_respect_the_owners_minimum()
    {
        Assert.Equal([(1, 384_000), (2, 192_000), (3, 96_000), (4, 48_000), (5, 24_000), (6, 12_000), (7, 6_000), (8, 3_000), (9, 1_500)], HfPlus.IqRates);
        Assert.Equal((1, 384_000), SpyServerProtocol.ChooseRate(HfPlus, 0));
        Assert.Equal((2, 192_000), SpyServerProtocol.ChooseRate(HfPlus, 200_000));
        Assert.Equal((1, 384_000), SpyServerProtocol.ChooseRate(HfPlus, 768_000));
        Assert.Equal((9, 1_500), SpyServerProtocol.ChooseRate(HfPlus, 1_000));
        Assert.Equal("Airspy HF+", HfPlus.DeviceName);
    }

    [Fact]
    public void Samples_convert_from_every_format()
    {
        var output = new float[4];
        Assert.Equal(4, SpyServerProtocol.ConvertIq([0, 128, 255, 64], SpyServerProtocol.FormatUInt8, output));
        Assert.Equal([-1f, 0f, 127f / 128f, -0.5f], output);

        Assert.Equal(2, SpyServerProtocol.ConvertIq([0x00, 0x40, 0x00, 0xC0], SpyServerProtocol.FormatInt16, output));
        Assert.Equal(0.5f, output[0]);
        Assert.Equal(-0.5f, output[1]);

        Assert.Equal(2, SpyServerProtocol.ConvertIq([0x00, 0x00, 0x40, 0x00, 0x00, 0xE0], SpyServerProtocol.FormatInt24, output));
        Assert.Equal(0.5f, output[0]);
        Assert.Equal(-0.25f, output[1]);

        var floats = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(floats, 0.125f);
        BinaryPrimitives.WriteSingleLittleEndian(floats.AsSpan(4), -0.75f);
        Assert.Equal(2, SpyServerProtocol.ConvertIq(floats, SpyServerProtocol.FormatFloat, output));
        Assert.Equal(-0.75f, output[1]);
    }

    [Theory]
    [InlineData("sdr://spy.example.net:5556", "spy.example.net", 5556)]
    [InlineData("spy.example.net:5557", "spy.example.net", 5557)]
    [InlineData("10.0.0.5", "10.0.0.5", 5555)]
    [InlineData(" sdr://spy.example.net ", "spy.example.net", 5555)]
    public void Addresses_are_read_as_typed_or_pasted(string text, string host, int port)
    {
        Assert.True(SpyServerProtocol.TryParseAddress(text, out var h, out var p));
        Assert.Equal(host, h);
        Assert.Equal(port, p);
        Assert.False(SpyServerProtocol.TryParseAddress("  ", out _, out _));
    }

    [Fact]
    public async Task A_controlling_client_streams_at_the_rate_it_chose()
    {
        using var server = new FakeSpyServer();
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000, 200_000, GainIndex: 5));

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.True(source.CanControl);
        Assert.Equal(192_000, source.SampleRate);
        Assert.Equal("Airspy HF+", source.Device!.DeviceName);
        Assert.Contains("in control", source.StatusMessage);
        await server.WaitForAsync(() => server.Setting(SpyServerProtocol.SettingStreamingEnabled) == 1);
        Assert.Equal("FlexDecoder", server.ClientName);
        Assert.Equal(1u, server.Setting(SpyServerProtocol.SettingStreamingMode));
        Assert.Equal(2u, server.Setting(SpyServerProtocol.SettingIqFormat));
        Assert.Equal(2u, server.Setting(SpyServerProtocol.SettingIqDecimation));
        Assert.Equal(7_074_000u, server.Setting(SpyServerProtocol.SettingIqFrequency));
        Assert.Equal(5u, server.Setting(SpyServerProtocol.SettingGain));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var block = await source.Samples.ReadAsync(timeout.Token);
        Assert.Equal(1920, block.SampleCount);
        Assert.Equal(7_074_000, block.CenterFrequencyHz);
        Assert.Equal(0.25f, block.Samples[0], 4);
        Assert.Equal(-0.5f, block.Samples[1], 4);
    }

    [Fact]
    public async Task Retune_and_gain_go_to_the_server()
    {
        using var server = new FakeSpyServer();
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000));
        await source.StartAsync();
        Assert.Equal(384_000, source.SampleRate);

        Assert.True(((ITunableSource)source).CanRetune);
        Assert.Null(await source.RetuneAsync(14_074_000));
        Assert.Null(await source.SetGainAsync(20));

        await server.WaitForAsync(() => server.Setting(SpyServerProtocol.SettingIqFrequency) == 14_074_000 && server.Setting(SpyServerProtocol.SettingGain) == 8);
        Assert.Equal(14_074_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.RetuneAsync(50_000_000));
    }

    [Fact]
    public async Task A_shared_client_tunes_only_within_the_span_and_leaves_the_gain()
    {
        using var server = new FakeSpyServer { CanControl = false };
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_100_000, GainIndex: 3));
        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.False(source.CanControl);
        Assert.Contains("tune within 6800–7400 kHz", source.StatusMessage);
        Assert.Contains("Another client", await source.RetuneAsync(14_074_000));
        Assert.Null(await source.RetuneAsync(7_200_000));
        Assert.Contains("Another client", await source.SetGainAsync(4));
        await server.WaitForAsync(() => server.Setting(SpyServerProtocol.SettingIqFrequency) == 7_200_000);
        Assert.Null(server.Setting(SpyServerProtocol.SettingGain));
    }

    [Fact]
    public async Task A_frequency_outside_the_shared_span_is_refused_at_start()
    {
        using var server = new FakeSpyServer { CanControl = false };
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 14_074_000));

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("6800–7400 kHz", source.StatusMessage);
    }

    [Fact]
    public async Task A_forced_format_is_used()
    {
        using var server = new FakeSpyServer { Device = HfPlus with { ForcedIqFormat = SpyServerProtocol.FormatUInt8 } };
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000));
        await source.StartAsync();

        await server.WaitForAsync(() => server.Setting(SpyServerProtocol.SettingIqFormat) == 1);
        Assert.Equal("8-bit", source.FormatName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var block = await source.Samples.ReadAsync(timeout.Token);
        Assert.Equal(0.25f, block.Samples[0], 2);
    }

    [Fact]
    public async Task A_server_without_a_device_is_explained()
    {
        using var server = new FakeSpyServer { Device = HfPlus with { DeviceType = 0 } };
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000));

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("no receiver ready", source.StatusMessage);
    }

    [Fact]
    public async Task Missing_messages_are_counted()
    {
        using var server = new FakeSpyServer { SkipEvery = 20 };
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000));
        await source.StartAsync();

        await server.WaitForAsync(() => source.Stats.LostPackets >= 2);
    }

    [Fact]
    public async Task A_closed_connection_faults_the_stream()
    {
        using var server = new FakeSpyServer();
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", server.Port, 7_074_000));
        await source.StartAsync();

        await server.DisconnectAsync();
        await server.WaitForAsync(() => source.State == SignalSourceState.Faulted);

        Assert.Contains("closed the connection", source.StatusMessage);
    }

    [Fact]
    public async Task Nobody_listening_is_explained()
    {
        var port = FreePort();
        await using var source = new SpyServerSource(new SpyServerOptions("127.0.0.1", port, 7_074_000));

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("Could not connect", source.StatusMessage);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>
    /// A SpyServer on loopback with an Airspy HF+: answers hello with device info and client sync,
    /// records the settings it is sent, and once streaming is enabled sends 16-bit I/Q of
    /// I = 0.25, Q = −0.5 (or 8-bit when the format asks).
    /// </summary>
    private sealed class FakeSpyServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<uint, uint> _settings = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private TcpClient? _client;

        public FakeSpyServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public SpyServerDeviceInfo Device { get; init; } = HfPlus;

        public bool CanControl { get; init; } = true;

        public int SkipEvery { get; init; }

        public string? ClientName { get; private set; }

        public uint? Setting(uint setting) => _settings.TryGetValue(setting, out var value) ? value : null;

        /// <summary>
        /// Hangs up the way a server that drops a client does: a FIN between whole messages. It waits
        /// for the client's start-up commands to be read first, because Windows answers a close with
        /// unread data still queued with a reset, which the client rightly reports as a failure.
        /// </summary>
        public async Task DisconnectAsync()
        {
            await WaitForAsync(() => Setting(SpyServerProtocol.SettingStreamingEnabled) == 1);
            await _writeLock.WaitAsync();
            try
            {
                _client!.Client.Shutdown(SocketShutdown.Send);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the server.");
                await Task.Delay(20);
            }
        }

        private async Task ServeAsync()
        {
            try
            {
                _client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var stream = _client.GetStream();
                _ = Task.Run(() => StreamIqAsync(stream));
                var header = new byte[8];
                while (!_cts.IsCancellationRequested)
                {
                    await stream.ReadExactlyAsync(header, _cts.Token);
                    var type = BinaryPrimitives.ReadUInt32LittleEndian(header);
                    var body = new byte[BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4))];
                    await stream.ReadExactlyAsync(body, _cts.Token);
                    if (type == SpyServerProtocol.CommandHello)
                    {
                        ClientName = System.Text.Encoding.ASCII.GetString(body, 4, body.Length - 4);
                        await SendAsync(stream, SpyServerProtocol.MessageDeviceInfo, 0, DeviceInfoBody());
                        await SendAsync(stream, SpyServerProtocol.MessageClientSync, 0, SyncBody());
                    }
                    else if (type == SpyServerProtocol.CommandSetSetting)
                    {
                        _settings[BinaryPrimitives.ReadUInt32LittleEndian(body)] = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4));
                    }
                }
            }
            catch (Exception)
            {
                // The test ended or closed the connection.
            }
        }

        private async Task StreamIqAsync(NetworkStream stream)
        {
            uint sequence = 0;
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(5, _cts.Token);
                    if (Setting(SpyServerProtocol.SettingStreamingEnabled) != 1)
                    {
                        continue;
                    }

                    var eightBit = Setting(SpyServerProtocol.SettingIqFormat) == 1;
                    const int pairs = 1000;
                    var body = new byte[pairs * (eightBit ? 2 : 4)];
                    for (var k = 0; k < pairs; k++)
                    {
                        if (eightBit)
                        {
                            body[2 * k] = 128 + 32;
                            body[(2 * k) + 1] = 128 - 64;
                        }
                        else
                        {
                            BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(4 * k), 8192);
                            BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan((4 * k) + 2), -16384);
                        }
                    }

                    if (SkipEvery > 0 && sequence % (uint)SkipEvery == (uint)SkipEvery - 1)
                    {
                        sequence++;
                    }

                    await SendAsync(stream, eightBit ? SpyServerProtocol.MessageUInt8Iq : SpyServerProtocol.MessageInt16Iq, sequence++, body);
                }
            }
            catch (Exception)
            {
                // The test ended or closed the connection.
            }
        }

        private async Task SendAsync(NetworkStream stream, int type, uint sequence, byte[] body)
        {
            var message = new byte[SpyServerProtocol.MessageHeaderLength + body.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(message, SpyServerProtocol.ProtocolVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), (uint)type);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), type >= 100 ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(12), sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(16), (uint)body.Length);
            body.CopyTo(message, SpyServerProtocol.MessageHeaderLength);
            await _writeLock.WaitAsync();
            try
            {
                await stream.WriteAsync(message, _cts.Token);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private byte[] DeviceInfoBody()
        {
            var d = Device;
            return Words([(uint)d.DeviceType, d.Serial, (uint)d.MaximumSampleRate, (uint)d.MaximumBandwidth, (uint)d.DecimationStageCount, (uint)d.GainStageCount,
                (uint)d.MaximumGainIndex, (uint)d.MinimumFrequency, (uint)d.MaximumFrequency, (uint)d.Resolution, (uint)d.MinimumIqDecimation, (uint)d.ForcedIqFormat]);
        }

        private byte[] SyncBody() => Words([CanControl ? 1u : 0u, 4, 7_100_000, 7_100_000, 7_100_000, 6_800_000, 7_400_000, 6_800_000, 7_400_000]);

        private static byte[] Words(uint[] words)
        {
            var bytes = new byte[4 * words.Length];
            for (var i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4 * i), words[i]);
            }

            return bytes;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _client?.Dispose();
            _listener.Stop();
        }
    }
}
