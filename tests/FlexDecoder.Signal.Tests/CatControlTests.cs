using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Cat;
using FlexDecoder.Signal.SoundCard;

namespace FlexDecoder.Signal.Tests;

public sealed class CatControlTests
{
    [Theory]
    [InlineData("localhost", "localhost", 4532)]
    [InlineData("192.168.1.20:4533", "192.168.1.20", 4533)]
    [InlineData(":4600", "localhost", 4600)]
    [InlineData(" shack-pc ", "shack-pc", 4532)]
    public void Addresses_parse(string text, string host, int port)
    {
        Assert.True(RigctldClient.TryParseAddress(text, out var h, out var p));
        Assert.Equal(host, h);
        Assert.Equal(port, p);
    }

    [Theory]
    [InlineData("")]
    [InlineData("host:0")]
    [InlineData("host:port")]
    [InlineData("http://host")]
    [InlineData("two words")]
    public void Bad_addresses_are_refused(string text) => Assert.False(RigctldClient.TryParseAddress(text, out _, out _));

    [Fact]
    public async Task Reads_and_sets_the_frequency_and_reads_the_mode()
    {
        await using var rig = new FakeRigctld();
        await using var client = new RigctldClient("127.0.0.1", rig.Port);

        await client.ConnectAsync();
        Assert.Equal(14_070_000, await client.GetFrequencyAsync());
        await client.SetFrequencyAsync(7_074_000.4);
        Assert.Equal(7_074_000, await client.GetFrequencyAsync());
        Assert.Equal("USB", await client.GetModeAsync());
        Assert.Contains("F 7074000", rig.Commands);
    }

    [Fact]
    public async Task A_refusal_names_the_hamlib_error()
    {
        await using var rig = new FakeRigctld { RefuseSet = "-9" };
        await using var client = new RigctldClient("127.0.0.1", rig.Port);

        var ex = await Assert.ThrowsAsync<CatException>(() => client.SetFrequencyAsync(99e9));

        Assert.Contains("the radio rejected the command", ex.Message);
    }

    [Fact]
    public async Task No_rigctld_is_explained()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var client = new RigctldClient("127.0.0.1", port);

        var ex = await Assert.ThrowsAsync<CatException>(() => client.ConnectAsync());

        Assert.Contains("is rigctld running?", ex.Message);
    }

    [Fact]
    public async Task A_dropped_link_is_reopened_once()
    {
        await using var rig = new FakeRigctld();
        await using var client = new RigctldClient("127.0.0.1", rig.Port);
        await client.GetFrequencyAsync();

        rig.DropClients();

        Assert.Equal(14_070_000, await client.GetFrequencyAsync());
    }

    [Fact]
    public async Task Cat_start_takes_the_radios_dial()
    {
        var rig = new FakeRig { Dial = 10_136_000, Mode = "PKTUSB" };
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.Equal(10_136_000, source.CenterFrequencyHz);
        Assert.Equal("PKTUSB", source.RigMode);
        Assert.True(source.CanRetune);
        Assert.Contains("tuned by fake rig", source.StatusMessage);
    }

    [Fact]
    public async Task A_radio_in_lsb_is_pointed_out()
    {
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: new FakeRig { Mode = "LSB" });

        await source.StartAsync();

        Assert.Contains("decoders expect USB", source.StatusMessage);
    }

    [Fact]
    public async Task No_answer_from_the_rig_faults_the_start()
    {
        var rig = new FakeRig { Error = new CatException("No answer from fake rig: is rigctld running?") };
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Equal("CAT: No answer from fake rig: is rigctld running?", source.StatusMessage);
    }

    [Fact]
    public async Task Retune_tunes_the_radio()
    {
        var rig = new FakeRig();
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);
        await source.StartAsync();

        Assert.Null(await source.RetuneAsync(7_074_000));

        Assert.Equal(7_074_000, rig.Dial);
        Assert.Equal(7_074_000, source.CenterFrequencyHz);
    }

    [Fact]
    public async Task Tuning_by_hand_is_followed()
    {
        var rig = new FakeRig();
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);
        await source.StartAsync();

        rig.Dial = 18_100_000;
        await source.PollDialAsync();

        Assert.Equal(18_100_000, source.CenterFrequencyHz);
    }

    [Fact]
    public async Task A_silent_rig_is_reported_without_stopping_the_audio()
    {
        var rig = new FakeRig();
        await using var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);
        await source.StartAsync();

        rig.Error = new CatException("fake rig did not answer \"f\".");
        for (var k = 0; k < 3; k++)
        {
            await source.PollDialAsync();
        }

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.Contains("may be stale", source.StatusMessage);

        rig.Error = null;
        await source.PollDialAsync();
        Assert.Contains("answering again", source.StatusMessage);
    }

    [Fact]
    public async Task Stopping_closes_the_cat_link()
    {
        var rig = new FakeRig();
        var source = new SoundCardSource(Options(), new FakeSoundCard(), rig: rig);
        await source.StartAsync();

        await source.StopAsync();

        Assert.True(rig.Closed);
    }

    [Fact]
    public void A_bad_cat_address_is_refused() =>
        Assert.Throws<ArgumentException>(() => new SoundCardSource(Options() with { Cat = new CatOptions(CatKind.Rigctld, "not an address") }, new FakeSoundCard()));

    private static SoundCardOptions Options() => new(null, "USB Audio CODEC", SoundCardMode.Left, 14_070_000);

    private sealed class FakeRig : IRigControl
    {
        public double Dial { get; set; } = 14_070_000;

        public string Mode { get; set; } = "USB";

        public Exception? Error { get; set; }

        public bool Closed { get; private set; }

        public string Description => "fake rig";

        public Task ConnectAsync(CancellationToken ct = default) => Error is null ? Task.CompletedTask : Task.FromException(Error);

        public Task<double> GetFrequencyAsync(CancellationToken ct = default) =>
            Error is null ? Task.FromResult(Dial) : Task.FromException<double>(Error);

        public Task SetFrequencyAsync(double hz, CancellationToken ct = default)
        {
            Dial = hz;
            return Task.CompletedTask;
        }

        public Task<string> GetModeAsync(CancellationToken ct = default) => Task.FromResult(Mode);

        public ValueTask DisposeAsync()
        {
            Closed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSoundCard : ISoundCardDriver, ISoundCardCapture
    {
        public IReadOnlyList<SoundCardDeviceInfo> ListDevices() => [];

        public ISoundCardCapture Open(string? id) => this;

        public string Name => "USB Audio CODEC";

        public SoundCardFormat Format => new(48_000, 2, 16, false);

        public event Action<ReadOnlyMemory<byte>>? DataAvailable { add { } remove { } }

        public event Action<Exception?>? Stopped { add { } remove { } }

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Answers rigctld's plain protocol on a loopback port, as rigctld with a dummy radio would.</summary>
    private sealed class FakeRigctld : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<TcpClient> _clients = [];
        private readonly Task _accepting;
        private double _dial = 14_070_000;

        public FakeRigctld()
        {
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string? RefuseSet { get; init; }

        public ConcurrentQueue<string> Commands { get; } = new();

        public void DropClients()
        {
            foreach (var client in _clients)
            {
                client.Client.Close();
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _clients.Add(client);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
                await using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { NewLine = "\n", AutoFlush = true };
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    Commands.Enqueue(line);
                    if (line == "f")
                    {
                        await writer.WriteLineAsync($"{_dial:0}");
                    }
                    else if (line == "m")
                    {
                        await writer.WriteLineAsync("USB\n2400");
                    }
                    else if (line.StartsWith("F ", StringComparison.Ordinal))
                    {
                        if (RefuseSet is { } code)
                        {
                            await writer.WriteLineAsync($"RPRT {code}");
                        }
                        else
                        {
                            _dial = double.Parse(line[2..], System.Globalization.CultureInfo.InvariantCulture);
                            await writer.WriteLineAsync("RPRT 0");
                        }
                    }
                    else
                    {
                        await writer.WriteLineAsync("RPRT -1");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            DropClients();
            await _accepting;
        }
    }
}
