using System.Net;
using System.Net.Sockets;
using System.Text;
using FlexDecoder.Signal.Flex;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Tests;

public sealed class FlexApiTests
{
    [Theory]
    [InlineData("V1.4.0.0", FlexApiLineKind.Version, "1.4.0.0", 0u, 0u)]
    [InlineData("H6F4EC23D", FlexApiLineKind.Handle, "6F4EC23D", 0x6F4EC23Du, 0u)]
    [InlineData("R12|0|0x40000000,0x42000000", FlexApiLineKind.Reply, "0x40000000,0x42000000", 12u, 0u)]
    [InlineData("R7|50000025|Stream not found", FlexApiLineKind.Reply, "Stream not found", 7u, 0x50000025u)]
    [InlineData("R3|0|", FlexApiLineKind.Reply, "", 3u, 0u)]
    [InlineData("R3|0", FlexApiLineKind.Reply, "", 3u, 0u)]
    [InlineData("R9|0|OK|debug text", FlexApiLineKind.Reply, "OK|debug text", 9u, 0u)]
    [InlineData("S6F4EC23D|display pan 0x40000000 center=8.900000", FlexApiLineKind.Status, "display pan 0x40000000 center=8.900000", 0x6F4EC23Du, 0u)]
    [InlineData("M10000001|Client connected", FlexApiLineKind.Message, "Client connected", 0x10000001u, 0u)]
    public void Parses_api_lines(string raw, FlexApiLineKind kind, string text, uint number, uint code)
    {
        var line = FlexApiLine.Parse(raw);

        Assert.Equal(kind, line.Kind);
        Assert.Equal(text, line.Text);
        Assert.Equal(number, line.Number);
        Assert.Equal(code, line.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("X123")]
    [InlineData("Rabc|0|x")]
    [InlineData("Snohandle")]
    public void Unrecognised_lines_are_unknown(string raw)
    {
        Assert.Equal(FlexApiLineKind.Unknown, FlexApiLine.Parse(raw).Kind);
    }

    [Theory]
    [InlineData("0x40000000,0x42000000", 0x40000000u)]
    [InlineData("20000001", 0x20000001u)]
    [InlineData("0x84000000", 0x84000000u)]
    [InlineData("", null)]
    [InlineData("OK", null)]
    public void Reads_leading_hex_id(string text, uint? expected)
    {
        Assert.Equal(expected, FlexApiLine.ParseLeadingHexId(text));
    }

    [Fact]
    public async Task Client_handshakes_sends_commands_and_matches_replies()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var received = new List<string>();

        var serverTask = Task.Run(async () =>
        {
            using var socket = await server.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("V3.4.23.0");
            await writer.WriteLineAsync("H1A2B3C4D");

            for (var i = 0; i < 2; i++)
            {
                var line = await reader.ReadLineAsync() ?? throw new IOException("Client closed early.");
                received.Add(line);
                var seq = line[1..line.IndexOf('|')];
                await writer.WriteLineAsync("S1A2B3C4D|stream 0x20000000 type=dax_iq daxiq_channel=1");
                await writer.WriteLineAsync(i == 0 ? $"R{seq}|0|0x20000000" : $"R{seq}|50000025|nope");
            }
        });

        await using var client = new FlexApiClient(NullLogger<FlexApiClient>.Instance);
        var statuses = new List<string>();
        client.StatusReceived += (_, s) => statuses.Add(s.Text);

        await client.ConnectAsync("127.0.0.1", port);
        var ok = await client.SendCommandAsync("stream create type=dax_iq daxiq_channel=1");
        var bad = await client.SendCommandAsync("stream remove 0x1");
        await serverTask;

        Assert.Equal("3.4.23.0", client.RadioVersion);
        Assert.Equal(0x1A2B3C4Du, client.Handle);
        Assert.True(ok.IsSuccess);
        Assert.Equal("0x20000000", ok.Message);
        Assert.False(bad.IsSuccess);
        Assert.Equal(0x50000025u, bad.Code);
        Assert.Equal(["C1|stream create type=dax_iq daxiq_channel=1", "C2|stream remove 0x1"], received);
        Assert.Equal(2, statuses.Count);
    }

    [Fact]
    public async Task Pending_command_fails_when_the_radio_disconnects()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var socket = await server.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var writer = new StreamWriter(stream) { NewLine = "\n", AutoFlush = true };
            await writer.WriteLineAsync("V1.0.0.0");
            await writer.WriteLineAsync("H00000001");
            await new StreamReader(stream).ReadLineAsync(); // read the command, then hang up
        });

        await using var client = new FlexApiClient(NullLogger<FlexApiClient>.Instance);
        string? reason = null;
        client.Disconnected += (_, r) => reason = r;
        await client.ConnectAsync("127.0.0.1", port);

        await Assert.ThrowsAsync<IOException>(() => client.SendCommandAsync("ping"));
        await serverTask;
        Assert.NotNull(reason);
    }
}

public sealed class FlexPanTrackingTests
{
    [Fact]
    public void Retune_with_partial_pan_status_updates_centre()
    {
        var source = new FlexDecoder.Signal.Flex.FlexDaxIqSource("127.0.0.1", 4992, 1,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

        source.OnStatus("display pan 0x40000000 center=13.276000 bandwidth=0.048 daxiq_channel=1");
        Assert.Equal(13_276_000, source.CenterFrequencyHz, 1);

        // SmartSDR sends only what changed when the pan is dragged.
        source.OnStatus("display pan 0x40000000 center=13.290000");
        Assert.Equal(13_290_000, source.CenterFrequencyHz, 1);

        // Another pan (another DAX channel) moving does not affect ours.
        source.OnStatus("display pan 0x40000001 center=7.100000 daxiq_channel=2");
        source.OnStatus("display pan 0x40000001 center=7.200000");
        Assert.Equal(13_290_000, source.CenterFrequencyHz, 1);
    }
}

public sealed class FlexPanAssignmentTests
{
    private static FlexDecoder.Signal.Flex.FlexDaxIqSource Source(int channel = 1) =>
        new("127.0.0.1", 4992, channel, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);

    [Fact]
    public void Chooses_a_panadapter_without_a_dax_iq_channel()
    {
        var source = Source();
        source.OnStatus("display pan 0x40000001 center=7.100000 daxiq_channel=2");
        source.OnStatus("display pan 0x40000000 center=13.303883 bandwidth=0.192 daxiq_channel=0");
        Assert.Equal((0x40000000u, (string?)null), source.ChoosePan());
    }

    [Fact]
    public void Takes_the_new_centre_from_a_retune_reply()
    {
        // Seen on a FLEX-8400: the client that retunes gets "OK 13.3" and no pan status.
        var source = Source();
        source.OnStatus("display pan 0x40000000 center=13.290000 daxiq_channel=1");
        Assert.Equal(13_290_000, source.CenterFrequencyHz, 1);

        source.ApplyRetuneReply("13.3", 13_300_000);
        Assert.Equal(13_300_000, source.CenterFrequencyHz, 1);

        source.ApplyRetuneReply("", 13_295_000);
        Assert.Equal(13_295_000, source.CenterFrequencyHz, 1);

        // A later partial status for our pan still applies.
        source.OnStatus("display pan 0x40000000 center=13.290000");
        Assert.Equal(13_290_000, source.CenterFrequencyHz, 1);
    }

    [Fact]
    public void Says_why_when_no_panadapter_is_free()
    {
        var source = Source();
        Assert.Contains("no panadapter", source.ChoosePan().Problem);

        source.OnStatus("display pan 0x40000001 center=7.100000 daxiq_channel=2");
        var (pan, problem) = source.ChoosePan();
        Assert.Null(pan);
        Assert.Contains("0x40000001 on DAX IQ 2", problem);

        source.OnStatus("display pan 0x40000001 removed");
        Assert.Contains("no panadapter", source.ChoosePan().Problem);
    }

    [Fact]
    public async Task Assigns_the_channel_when_no_panadapter_has_it()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var received = new List<string>();
        using var stop = new CancellationTokenSource();

        var serverTask = Task.Run(async () =>
        {
            using var socket = await server.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("V1.4.0.0");
            await writer.WriteLineAsync("H1A2B3C4D");
            while (await reader.ReadLineAsync(stop.Token) is { } line)
            {
                var bar = line.IndexOf('|');
                var seq = line[1..bar];
                var command = line[(bar + 1)..];
                lock (received)
                {
                    received.Add(command);
                }

                if (command == "sub pan all")
                {
                    await writer.WriteLineAsync("S1A2B3C4D|display pan 0x40000000 center=13.303883 bandwidth=0.192000 daxiq_channel=0");
                }

                await writer.WriteLineAsync(command.StartsWith("stream create", StringComparison.Ordinal) ? $"R{seq}|0|20000000" : $"R{seq}|0|");
            }
        });

        var source = new FlexDecoder.Signal.Flex.FlexDaxIqSource("127.0.0.1", port, 1,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance) { PanStatusWait = TimeSpan.FromMilliseconds(300) };
        await source.StartAsync();
        try
        {
            Assert.Equal(FlexDecoder.Signal.SignalSourceState.Running, source.State);
            lock (received)
            {
                Assert.Contains("display panafall set 0x40000000 daxiq_channel=1", received);
            }

            Assert.Equal(13_303_883, source.CenterFrequencyHz, 1);
        }
        finally
        {
            await source.StopAsync();
            await stop.CancelAsync();
            try
            {
                await serverTask;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
        }
    }
}

public sealed class FlexDaxIqRateTests
{
    /// <summary>
    /// A fake radio: a pan on DAX IQ 1 at 13.303883 MHz and a DAX IQ stream 0x20000000 at 48 kHz;
    /// other commands get what the given answer says (reply after "R&lt;seq&gt;|", and a status line or null).
    /// </summary>
    private sealed class FakeRadio : IAsyncDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;

        public FakeRadio(Func<string, (string Reply, string? Status)> answer)
        {
            _server.Start();
            Port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _task = Task.Run(async () =>
            {
                using var socket = await _server.AcceptTcpClientAsync(_stop.Token);
                var stream = socket.GetStream();
                var reader = new StreamReader(stream, Encoding.UTF8);
                var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("V3.4.23.0");
                await writer.WriteLineAsync("H1A2B3C4D");
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var bar = line.IndexOf('|');
                    var seq = line[1..bar];
                    var command = line[(bar + 1)..];
                    lock (Received)
                    {
                        Received.Add(command);
                    }

                    var (replyText, status) = command switch
                    {
                        "sub pan all" => ("0|", "display pan 0x40000000 center=13.303883 bandwidth=0.192000 daxiq_channel=1"),
                        _ when command.StartsWith("stream create", StringComparison.Ordinal) =>
                            ("0|20000000", "stream 0x20000000 type=dax_iq daxiq_channel=1 pan=0x40000000 daxiq_rate=48000 active=1"),
                        _ => answer(command),
                    };

                    if (status is not null)
                    {
                        await writer.WriteLineAsync($"S1A2B3C4D|{status}");
                    }

                    await writer.WriteLineAsync($"R{seq}|{replyText}");
                }
            });
        }

        public int Port { get; }

        public List<string> Received { get; } = [];

        public string[] Commands()
        {
            lock (Received)
            {
                return [.. Received];
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _server.Stop();
            try
            {
                await _task;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }
    }

    private static FlexDaxIqSource Source(int port, int rate = FlexDaxIqSource.DefaultDaxIqRate) =>
        new("127.0.0.1", port, 1, NullLoggerFactory.Instance, rate) { PanStatusWait = TimeSpan.FromMilliseconds(300) };

    [Fact]
    public async Task Asks_for_192_kHz_on_the_new_stream()
    {
        await using var radio = new FakeRadio(command => command.StartsWith("stream set", StringComparison.Ordinal)
            ? ("0|", "stream 0x20000000 daxiq_rate=192000")
            : ("0|", null));
        var source = Source(radio.Port);
        await source.StartAsync();
        try
        {
            Assert.Equal(SignalSourceState.Running, source.State);
            Assert.Contains("stream set 0x20000000 daxiq_rate=192000", radio.Commands());
            Assert.DoesNotContain(radio.Commands(), c => c.StartsWith("dax iq set", StringComparison.Ordinal));
            Assert.Equal(192_000, source.SampleRate);
            Assert.Equal(13_303_883, source.CenterFrequencyHz, 1);
        }
        finally
        {
            await source.StopAsync();
        }
    }

    [Fact]
    public async Task Asks_for_the_rate_chosen_in_settings()
    {
        await using var radio = new FakeRadio(_ => ("0|", null));
        var source = Source(radio.Port, 96_000);
        await source.StartAsync();
        try
        {
            Assert.Contains("stream set 0x20000000 daxiq_rate=96000", radio.Commands());
            Assert.Equal(96_000, source.SampleRate);
        }
        finally
        {
            await source.StopAsync();
        }
    }

    [Fact]
    public async Task Falls_back_to_the_old_command_when_stream_set_is_refused()
    {
        await using var radio = new FakeRadio(command => command.StartsWith("stream set", StringComparison.Ordinal)
            ? ("50000016|Unknown command", null)
            : ("0|", null));
        var source = Source(radio.Port);
        await source.StartAsync();
        try
        {
            Assert.Contains("dax iq set 1 rate=192000", radio.Commands());
            Assert.Equal(192_000, source.SampleRate);
        }
        finally
        {
            await source.StopAsync();
        }
    }

    [Fact]
    public async Task Keeps_the_radio_rate_and_warns_when_refused()
    {
        await using var radio = new FakeRadio(command =>
            command.StartsWith("stream set", StringComparison.Ordinal) || command.StartsWith("dax iq set", StringComparison.Ordinal)
                ? ("50000016|Invalid rate", null)
                : ("0|", null));
        var source = Source(radio.Port);
        await source.StartAsync();
        try
        {
            Assert.Equal(SignalSourceState.Running, source.State);
            Assert.Equal(48_000, source.SampleRate);
            Assert.Contains("refused a 192 kHz DAX IQ rate", source.StatusMessage);
            Assert.Contains("48 kHz", source.StatusMessage);
        }
        finally
        {
            await source.StopAsync();
        }
    }

    [Fact]
    public void Partial_stream_status_updates_the_rate()
    {
        var source = new FlexDaxIqSource("127.0.0.1", 4992, 1, NullLoggerFactory.Instance);
        source.OnStatus("display pan 0x40000000 center=13.303883 daxiq_channel=1");
        source.OnStatus("stream 0x20000000 type=dax_iq daxiq_channel=1 daxiq_rate=48000");
        Assert.Equal(48_000, source.SampleRate);

        source.OnStatus("stream 0x20000000 daxiq_rate=192000");
        Assert.Equal(192_000, source.SampleRate);

        // Someone else's stream changing does not.
        source.OnStatus("stream 0x20000001 daxiq_rate=24000");
        Assert.Equal(192_000, source.SampleRate);
    }

    [Fact]
    public void Another_clients_stream_on_the_same_channel_does_not_change_the_rate()
    {
        // As on 2026-12-10: a second client opened its own 96 kHz stream on DAX IQ 1 while ours
        // ran at 192 kHz, and its full status (which names the channel) was taken as ours.
        var source = new FlexDaxIqSource("127.0.0.1", 4992, 1, NullLoggerFactory.Instance);
        source.OnStatus("display pan 0x40000000 center=14.080000 daxiq_channel=1");
        source.OnStatus("stream 0x20000000 type=dax_iq daxiq_channel=1 pan=0x40000000 daxiq_rate=192000 active=1");
        Assert.Equal(192_000, source.SampleRate);

        source.OnStatus("stream 0x20000001 type=dax_iq daxiq_channel=1 pan=0x40000000 daxiq_rate=96000 active=1");
        Assert.Equal(192_000, source.SampleRate);
        Assert.Equal(0x20000000u, source.StreamId);
    }

    [Fact]
    public async Task The_stream_create_reply_names_our_stream_over_one_seen_before()
    {
        await using var radio = new FakeRadio(command => command switch
        {
            "sub dax_iq all" => ("0|", "stream 0x20000005 type=dax_iq daxiq_channel=1 daxiq_rate=96000 active=1"),
            _ when command.StartsWith("stream set", StringComparison.Ordinal) => ("0|", "stream 0x20000000 daxiq_rate=192000"),
            _ => ("0|", null),
        });
        var source = Source(radio.Port);
        await source.StartAsync();
        try
        {
            Assert.Equal(0x20000000u, source.StreamId);
            Assert.Contains("stream set 0x20000000 daxiq_rate=192000", radio.Commands());
            Assert.Equal(192_000, source.SampleRate);

            source.OnStatus("stream 0x20000005 daxiq_rate=48000");
            Assert.Equal(192_000, source.SampleRate);
        }
        finally
        {
            await source.StopAsync();
        }
    }

    private static FlexDaxIqSource ReportedAt(int rate)
    {
        var source = new FlexDaxIqSource("127.0.0.1", 4992, 1, NullLoggerFactory.Instance);
        source.OnStatus("display pan 0x40000000 center=7.074495 daxiq_channel=1");
        source.OnStatus($"stream 0x20000000 type=dax_iq daxiq_channel=1 daxiq_rate={rate}");
        Assert.Equal(rate, source.SampleRate);
        return source;
    }

    [Fact]
    public void Samples_arriving_at_another_rate_replace_a_wrong_report()
    {
        var source = ReportedAt(96_000);
        source.CheckRateAgainstMeasurement(191_870, 0);
        Assert.Equal(96_000, source.SampleRate); // one window is not enough

        source.CheckRateAgainstMeasurement(192_040, 0);
        Assert.Equal(192_000, source.SampleRate);
        Assert.Equal(7_074_495, source.CenterFrequencyHz, 1);

        // And it stays: the measurement now agrees.
        source.CheckRateAgainstMeasurement(191_990, 0);
        source.CheckRateAgainstMeasurement(192_010, 0);
        Assert.Equal(192_000, source.SampleRate);
    }

    [Fact]
    public void A_single_odd_measurement_does_not_change_the_rate()
    {
        var source = ReportedAt(192_000);
        source.CheckRateAgainstMeasurement(96_100, 0);
        source.CheckRateAgainstMeasurement(191_900, 0);
        source.CheckRateAgainstMeasurement(96_050, 0);
        source.CheckRateAgainstMeasurement(192_100, 0);
        Assert.Equal(192_000, source.SampleRate);

        // Between rates: not a DAX IQ rate at all, so no evidence either way.
        source.CheckRateAgainstMeasurement(140_000, 0);
        source.CheckRateAgainstMeasurement(141_000, 0);
        Assert.Equal(192_000, source.SampleRate);
    }

    [Fact]
    public void A_low_measurement_from_lost_packets_does_not_lower_the_rate()
    {
        var source = ReportedAt(192_000);
        source.CheckRateAgainstMeasurement(96_200, 400);
        source.CheckRateAgainstMeasurement(96_100, 800);
        source.CheckRateAgainstMeasurement(96_150, 1200);
        Assert.Equal(192_000, source.SampleRate);

        // Without losses, a steady low rate is believed.
        source.CheckRateAgainstMeasurement(96_000, 1200);
        source.CheckRateAgainstMeasurement(96_010, 1200);
        Assert.Equal(96_000, source.SampleRate);
    }

    [Fact]
    public void Rejects_rates_the_radio_does_not_offer()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FlexDaxIqSource("127.0.0.1", 4992, 1, NullLoggerFactory.Instance, 100_000));
    }
}
