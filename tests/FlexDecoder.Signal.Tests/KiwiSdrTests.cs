using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Kiwi;

namespace FlexDecoder.Signal.Tests;

public sealed class KiwiSdrTests
{
    [Fact]
    public void Message_frames_split_into_parameters()
    {
        var frame = KiwiProtocol.Parse(Msg("audio_rate=12000 sample_rate=12001.135 down"));

        var msg = Assert.IsType<KiwiMessage>(frame);
        Assert.Equal(
            [new("audio_rate", "12000"), new("sample_rate", "12001.135"), new KeyValuePair<string, string?>("down", null)],
            msg.Parameters);
    }

    [Fact]
    public void Iq_sound_frames_skip_the_gps_header_and_read_big_endian_pairs()
    {
        var frame = KiwiProtocol.Parse(Snd(flags: KiwiProtocol.FlagStereo | KiwiProtocol.FlagAdcOverflow, seq: 0x01020304, smeter: 470, [16384, -16384, 1, -32768]));

        var sound = Assert.IsType<KiwiSound>(frame);
        Assert.Equal(0x01020304u, sound.Sequence);
        Assert.Equal(-80, sound.RssiDbm, 6);
        Assert.True(sound.AdcOverflow);
        Assert.Equal([0.5f, -0.5f, 1 / 32768f, -1f], sound.Samples);
    }

    [Fact]
    public void Little_endian_flag_is_honoured()
    {
        var frame = KiwiProtocol.Parse(Snd(flags: KiwiProtocol.FlagStereo | KiwiProtocol.FlagLittleEndian, seq: 1, smeter: 0, [16384, -8192], littleEndian: true));

        Assert.Equal([0.5f, -0.25f], Assert.IsType<KiwiSound>(frame).Samples);
    }

    [Fact]
    public void Mono_or_compressed_sound_gives_no_samples()
    {
        Assert.Empty(Assert.IsType<KiwiSound>(KiwiProtocol.Parse(Snd(flags: 0, seq: 1, smeter: 0, [1, 2]))).Samples);
        Assert.Empty(Assert.IsType<KiwiSound>(KiwiProtocol.Parse(Snd(flags: KiwiProtocol.FlagStereo | KiwiProtocol.FlagCompressed, seq: 1, smeter: 0, [1, 2]))).Samples);
    }

    [Fact]
    public void Other_tags_are_passed_over() =>
        Assert.Equal("W/F", Assert.IsType<KiwiOtherFrame>(KiwiProtocol.Parse(Encoding.ASCII.GetBytes("W/F xxxx"))).Tag);

    [Theory]
    [InlineData("kiwi.example.net", "kiwi.example.net", 8073)]
    [InlineData("kiwi.example.net:8074", "kiwi.example.net", 8074)]
    [InlineData("  10.0.0.5:8073 ", "10.0.0.5", 8073)]
    [InlineData("http://kiwi.example.net:8073/?f=10000iqz8", "kiwi.example.net", 8073)]
    [InlineData("http://kiwi.example.net/", "kiwi.example.net", 8073)]
    public void Addresses_parse(string text, string host, int port)
    {
        Assert.True(KiwiProtocol.TryParseAddress(text, out var h, out var p));
        Assert.Equal((host, port), (h, p));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a host")]
    public void Non_addresses_are_refused(string text) => Assert.False(KiwiProtocol.TryParseAddress(text, out _, out _));

    [Fact]
    public void Commands_match_the_reference_client()
    {
        Assert.Equal("SET auth t=kiwi p=", KiwiProtocol.Auth(null));
        Assert.Equal("SET auth t=prot p=se%20cret", KiwiProtocol.Auth("se cret"));
        Assert.Equal("SET AR OK in=12000 out=44100", KiwiProtocol.AudioRateOk(12000));
        Assert.Equal("SET mod=iq low_cut=-5000 high_cut=5000 freq=8942.000", KiwiProtocol.IqMode(8_942_000, 5000));
        Assert.Equal("SET agc=0 hang=0 thresh=-100 slope=6 decay=1000 manGain=40", KiwiProtocol.Agc(false, 40));
        Assert.Equal(5000, KiwiProtocol.HalfWidthFor(12001.135));
        Assert.Equal(9000, KiwiProtocol.HalfWidthFor(20250));
        Assert.Equal(new Uri("ws://kiwi.example.net:8073/1765400000/SND"), KiwiProtocol.SoundUri("kiwi.example.net", 8073, 1765400000));
    }

    [Fact]
    public async Task Start_authenticates_answers_the_rates_and_sets_up_iq()
    {
        var transport = new FakeTransport();
        await using var source = new KiwiSdrSource("kiwi.example.net", 8073, 8_942_000, transportFactory: () => transport);

        var start = source.StartAsync();
        await transport.WaitForSentAsync("SET auth t=kiwi p=");
        transport.Serve(Msg("audio_rate=12000"));
        transport.Serve(Msg("bandwidth=30000000 sample_rate=12001.135"));
        await start;

        Assert.Equal(SignalSourceState.Running, source.State);
        Assert.Equal(12001.135, source.SampleRate);
        Assert.Equal(8_942_000, source.CenterFrequencyHz);
        Assert.StartsWith("ws://kiwi.example.net:8073/", transport.Uri!.ToString());
        Assert.EndsWith("/SND", transport.Uri.ToString());
        Assert.Contains("SET AR OK in=12000 out=44100", transport.Sent);
        Assert.Contains("SET mod=iq low_cut=-5000 high_cut=5000 freq=8942.000", transport.Sent);
        Assert.Contains("SET agc=1 hang=0 thresh=-100 slope=6 decay=1000 manGain=50", transport.Sent);
        Assert.Contains("SET compression=0", transport.Sent);
        Assert.Contains("SET ident_user=FlexDecoder", transport.Sent);
        Assert.Equal(30e6, source.MaxFrequencyHz);
    }

    [Fact]
    public async Task Sound_frames_are_published()
    {
        var (source, transport) = await StartedAsync();
        await using var _ = source;

        transport.Serve(Snd(KiwiProtocol.FlagStereo, 1, 500, [16384, -16384, 8192, -8192]));

        var block = await source.Samples.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([0.5f, -0.5f, 0.25f, -0.25f], block.Samples);
        Assert.Equal(12001.135, block.SampleRate);
        Assert.Equal(-77, source.RssiDbm, 6);
    }

    [Fact]
    public async Task Retune_sends_the_new_centre()
    {
        var (source, transport) = await StartedAsync();
        await using var _ = source;

        Assert.Null(await source.RetuneAsync(13_270_000));

        Assert.Equal("SET mod=iq low_cut=-5000 high_cut=5000 freq=13270.000", transport.Sent.Last());
        Assert.Equal(13_270_000, source.CenterFrequencyHz);
        Assert.Contains("outside", await source.RetuneAsync(33e6));
    }

    [Fact]
    public async Task Gain_changes_are_sent_while_running()
    {
        var (source, transport) = await StartedAsync();
        await using var _ = source;

        Assert.Null(await source.SetAgcAsync(false, 70));

        Assert.Equal("SET agc=0 hang=0 thresh=-100 slope=6 decay=1000 manGain=70", transport.Sent.Last());
    }

    [Theory]
    [InlineData("too_busy=4", "All 4 channels")]
    [InlineData("badp=1", "needs a password")]
    [InlineData("down", "is down")]
    [InlineData("redirect=http%3A%2F%2Fnew.example.net%3A8073", "moved to http://new.example.net:8073")]
    public async Task Refusals_fault_the_start_with_the_kiwis_reason(string message, string expected)
    {
        var transport = new FakeTransport();
        await using var source = new KiwiSdrSource("kiwi.example.net", 8073, 10_000_000, transportFactory: () => transport);

        var start = source.StartAsync();
        await transport.WaitForSentAsync("SET auth t=kiwi p=");
        transport.Serve(Msg(message));
        await start;

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains(expected, source.StatusMessage);
        Assert.True(transport.Disposed);
    }

    [Fact]
    public async Task A_closed_connection_faults_the_running_stream()
    {
        var (source, transport) = await StartedAsync();
        await using var _ = source;

        transport.Close();
        await WaitAsync(() => source.State != SignalSourceState.Running);

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("time limit", source.StatusMessage);
    }

    [Fact]
    public async Task A_failed_connect_faults_the_start()
    {
        var transport = new FakeTransport { ConnectError = new System.Net.WebSockets.WebSocketException("refused") };
        await using var source = new KiwiSdrSource("kiwi.example.net", 8073, 10_000_000, transportFactory: () => transport);

        await source.StartAsync();

        Assert.Equal(SignalSourceState.Faulted, source.State);
        Assert.Contains("Could not connect", source.StatusMessage);
    }

    [Fact]
    public async Task Stop_closes_the_connection()
    {
        var (source, transport) = await StartedAsync();

        await source.StopAsync();

        Assert.Equal(SignalSourceState.Stopped, source.State);
        Assert.True(transport.Disposed);
    }

    private static async Task<(KiwiSdrSource, FakeTransport)> StartedAsync()
    {
        var transport = new FakeTransport();
        var source = new KiwiSdrSource("kiwi.example.net", 8073, 10_000_000, transportFactory: () => transport);
        var start = source.StartAsync();
        await transport.WaitForSentAsync("SET auth t=kiwi p=");
        transport.Serve(Msg("audio_rate=12000 sample_rate=12001.135"));
        await start;
        Assert.Equal(SignalSourceState.Running, source.State);
        return (source, transport);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    private static byte[] Msg(string body) => Encoding.ASCII.GetBytes("MSG " + body);

    private static byte[] Snd(int flags, uint seq, ushort smeter, short[] samples, bool littleEndian = false)
    {
        var frame = new byte[3 + 7 + 10 + (2 * samples.Length)];
        Encoding.ASCII.GetBytes("SND").CopyTo(frame, 0);
        frame[3] = (byte)flags;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8), smeter);
        for (var k = 0; k < samples.Length; k++)
        {
            var at = frame.AsSpan(20 + (2 * k), 2);
            if (littleEndian)
            {
                BinaryPrimitives.WriteInt16LittleEndian(at, samples[k]);
            }
            else
            {
                BinaryPrimitives.WriteInt16BigEndian(at, samples[k]);
            }
        }

        return frame;
    }

    private sealed class FakeTransport : IKiwiTransport
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();
        private readonly List<string> _sent = [];

        public Exception? ConnectError { get; init; }

        public Uri? Uri { get; private set; }

        public bool Disposed { get; private set; }

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_sent)
                {
                    return [.. _sent];
                }
            }
        }

        public Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            Uri = uri;
            return ConnectError is null ? Task.CompletedTask : Task.FromException(ConnectError);
        }

        public Task SendAsync(string text, CancellationToken ct)
        {
            lock (_sent)
            {
                // Keepalives come on a timer; leave them out so tests can look at the last command.
                if (text != KiwiProtocol.Keepalive)
                {
                    _sent.Add(text);
                }
            }

            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken ct) => await _incoming.Reader.ReadAsync(ct);

        public void Serve(byte[] frame) => _incoming.Writer.TryWrite(frame);

        public void Close() => _incoming.Writer.TryWrite(null);

        public async Task WaitForSentAsync(string text)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!Sent.Contains(text) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Contains(text, Sent);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
