using System.Collections.Concurrent;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Tones;
using FlexDecoder.Signal;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Engine.Tests;

public sealed class DecoderEngineTests : IAsyncLifetime
{
    private const double Rate = 192_000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));
    private readonly ProbeMode _probe = new();
    private readonly ConcurrentQueue<DecodeEvent> _events = new();
    private readonly List<(FakeSource Source, SampleFanOut FanOut, CancellationTokenSource Cts, Task Pump, IAsyncDisposable Attachment)> _streams = [];
    private JsonSettingsService _settings = null!;
    private DecoderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _settings = new JsonSettingsService(Path.Combine(_dir, "settings.json"), NullLogger<JsonSettingsService>.Instance);
        _engine = new DecoderEngine([_probe, new CarrierMode()], _settings, NullLoggerFactory.Instance);
        _engine.EventReceived += (_, e) => _events.Enqueue(e);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var s in _streams)
        {
            await s.Attachment.DisposeAsync();
            await s.Cts.CancelAsync();
            await s.Pump;
        }

        await _engine.DisposeAsync();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private async Task<FakeSource> StartStream(string name)
    {
        var source = new FakeSource(name);
        await source.StartAsync();
        var fanOut = new SampleFanOut();
        var cts = new CancellationTokenSource();
        var pump = Task.Run(() => fanOut.RunAsync(source, cts.Token));
        var attachment = _engine.Attach(source, fanOut);
        _streams.Add((source, fanOut, cts, pump, attachment));
        return source;
    }

    private static float[] Silence(int pairs = 19_200) => new float[pairs * 2];

    [Fact]
    public async Task A_modes_own_channels_are_decoded_where_covered_and_listed_only_then()
    {
        _probe.SetAuto(14_100_000, 7_100_000);
        var stream = await StartStream("A");
        stream.Push(Silence(), Rate, 14_070_000);
        stream.Push(Silence(), Rate, 14_070_000);

        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen > 0));
        var status = Assert.Single(_engine.GetChannelStatuses());
        Assert.True(status.Auto);
        Assert.Equal(14_100_000, status.FrequencyHz);
        Assert.Equal(ChannelState.Running, status.State);
        Assert.Empty(_settings.Current.Channels);

        // A user channel on the same frequency replaces the mode's own.
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        stream.Push(Silence(), Rate, 14_070_000);
        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses() is [{ Auto: false, State: ChannelState.Running }]));

        _probe.SetAuto();
        _engine.RemoveChannel(_engine.GetChannelStatuses()[0].Id);
        stream.Push(Silence(), Rate, 14_070_000);
        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses().Count == 0));
    }

    [Fact]
    public async Task Blocks_are_timed_by_counting_samples()
    {
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var stream = await StartStream("A");
        for (var i = 0; i < 5; i++)
        {
            stream.Push(Silence(), Rate, 14_070_000);
        }

        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen >= 4 * 800));
        var blocks = _probe.Blocks.ToArray();
        for (var i = 1; i < blocks.Length; i++)
        {
            var expected = blocks[i - 1].Time + TimeSpan.FromSeconds(blocks[i - 1].Pairs / 8000.0);
            Assert.True(Math.Abs((blocks[i].Time - expected).TotalMilliseconds) < 5, $"block {i} is {(blocks[i].Time - expected).TotalMilliseconds} ms off");
        }
    }

    [Fact]
    public async Task Stopping_a_stream_flushes_its_channels()
    {
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var stream = await StartStream("A");
        stream.Push(Silence(), Rate, 14_070_000);
        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen > 0));
        Assert.Equal(0, _probe.Flushes);

        var attachment = _streams[0].Attachment;
        await attachment.DisposeAsync();
        Assert.True(_probe.Flushes >= 1);
    }

    [Fact]
    public async Task A_quiet_stream_flushes_its_channels_once()
    {
        var saved = StreamDecoderHost.IdleFlushAfter;
        StreamDecoderHost.IdleFlushAfter = TimeSpan.FromMilliseconds(200);
        try
        {
            _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
            var stream = await StartStream("A");
            stream.Push(Silence(), Rate, 14_070_000);
            Assert.True(await TestSignals.WaitFor(() => _probe.Flushes == 1));
            await Task.Delay(600);
            Assert.Equal(1, _probe.Flushes);

            stream.Push(Silence(), Rate, 14_070_000);
            Assert.True(await TestSignals.WaitFor(() => _probe.Flushes == 2));
        }
        finally
        {
            StreamDecoderHost.IdleFlushAfter = saved;
        }
    }

    [Fact]
    public async Task Channel_inside_the_stream_is_decoded_at_the_modes_rate()
    {
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var stream = await StartStream("A");

        stream.Push(Silence(), Rate, 14_070_000);
        stream.Push(Silence(), Rate, 14_070_000);

        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen > 0));
        var status = Assert.Single(_engine.GetChannelStatuses());
        Assert.Equal(ChannelState.Running, status.State);
        Assert.Equal("A", status.Stream);
        Assert.Equal(8000, status.BasebandRate);
        Assert.True(await TestSignals.WaitFor(() => _events.Any(e => e is DecodedMessage { ModeId: ProbeMode.ModeId, FrequencyHz: 14_100_000, Source: "A" })));
    }

    [Fact]
    public async Task A_channel_that_cannot_start_says_why_instead_of_no_stream()
    {
        _probe.RefuseWith = "The probe needs a quieter band.";
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var stream = await StartStream("A");
        stream.Push(Silence(), Rate, 14_070_000);

        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses() is [{ State: ChannelState.Failed }]));
        var status = Assert.Single(_engine.GetChannelStatuses());
        Assert.Equal("A", status.Stream);
        Assert.Equal("The probe needs a quieter band.", status.Error);

        // Tried again on the next retune: once the mode accepts, the channel runs.
        _probe.RefuseWith = null;
        stream.Push(Silence(), Rate, 14_080_000);
        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses() is [{ State: ChannelState.Running, Error: null }]));
    }

    [Fact]
    public async Task A_modes_own_channel_that_cannot_start_is_listed_as_failed()
    {
        _probe.RefuseWith = "refused";
        _probe.SetAuto(14_100_000);
        var stream = await StartStream("A");
        stream.Push(Silence(), Rate, 14_070_000);

        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses() is [{ State: ChannelState.Failed, Auto: true, Error: "refused" }]));
    }

    [Fact]
    public void Argument_exceptions_read_as_one_plain_line()
    {
        var ex = new ArgumentOutOfRangeException("channelDialHz", 5.0, "Channel 7100.0 kHz is outside the stream.");
        Assert.Equal("Channel 7100.0 kHz is outside the stream.", ChannelStartFailure.Describe(ex));
    }

    [Fact]
    public async Task Channel_outside_every_stream_is_not_covered()
    {
        _engine.AddChannel(ProbeMode.ModeId, 7_100_000);
        var stream = await StartStream("A");

        stream.Push(Silence(), Rate, 14_070_000);
        await Task.Delay(300);

        Assert.Equal(ChannelState.NotCovered, Assert.Single(_engine.GetChannelStatuses()).State);
        Assert.Equal(0, _probe.DecodersCreated);
    }

    [Fact]
    public async Task Overlapping_streams_decode_a_channel_once()
    {
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var a = await StartStream("A");
        var b = await StartStream("B");

        a.Push(Silence(), Rate, 14_070_000);
        b.Push(Silence(), Rate, 14_110_000);
        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen > 0));
        a.Push(Silence(), Rate, 14_070_000);
        b.Push(Silence(), Rate, 14_110_000);
        await Task.Delay(300);

        // Whichever stream reported first keeps it.
        Assert.Equal(1, _probe.DecodersCreated);
        Assert.Contains(Assert.Single(_engine.GetChannelStatuses()).Stream, new[] { "A", "B" });
    }

    [Fact]
    public async Task Retuning_the_stream_keeps_the_decoder_while_the_channel_still_fits()
    {
        _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        var stream = await StartStream("A");

        stream.Push(Silence(), Rate, 14_070_000);
        Assert.True(await TestSignals.WaitFor(() => _probe.SamplesSeen > 0));
        stream.Push(Silence(), Rate, 14_080_000);
        stream.Push(Silence(), Rate, 14_080_000);
        await Task.Delay(300);
        Assert.Equal(1, _probe.DecodersCreated);

        // Now outside: the channel stops.
        stream.Push(Silence(), Rate, 13_000_000);
        Assert.True(await TestSignals.WaitFor(() => _engine.GetChannelStatuses()[0].State == ChannelState.NotCovered));
    }

    [Fact]
    public async Task Disabled_channel_is_not_decoded_and_settings_remember_channels()
    {
        var id = _engine.AddChannel(ProbeMode.ModeId, 14_100_000);
        _engine.SetEnabled(id, false);
        var stream = await StartStream("A");

        stream.Push(Silence(), Rate, 14_070_000);
        await Task.Delay(300);

        Assert.Equal(ChannelState.Disabled, Assert.Single(_engine.GetChannelStatuses()).State);
        var saved = Assert.Single(_settings.Current.Channels);
        Assert.False(saved.Enabled);
        Assert.Equal(14_100_000, saved.FrequencyHz);
    }

    [Fact]
    public async Task Carrier_detector_finds_a_tone_end_to_end()
    {
        const double channelHz = 10_000_000;
        _engine.AddChannel(CarrierMode.ModeId, channelHz);
        var stream = await StartStream("A");
        var random = new Random(1);
        var phase = 0.0;

        // Tone 300 Hz above the channel, 30 kHz from the stream centre, well above the noise.
        for (var i = 0; i < 40 && !_events.Any(e => e.ModeId == CarrierMode.ModeId); i++)
        {
            stream.Push(TestSignals.Tone(19_200, Rate, 30_300, 0.01, 1e-6, random, ref phase), Rate, channelHz - 30_000);
            await Task.Delay(20);
        }

        Assert.True(await TestSignals.WaitFor(() => _events.Any(e => e.ModeId == CarrierMode.ModeId)));
        var message = Assert.IsType<DecodedMessage>(_events.First(e => e.ModeId == CarrierMode.ModeId));
        Assert.StartsWith("Carrier on at +30", message.Summary);
    }

    /// <summary>Counts what it is given and reports the first block.</summary>
    private sealed class ProbeMode : IAutoChannelMode
    {
        public const string ModeId = "probe";
        private long _samples;
        private int _created;
        private int _flushes;
        private IReadOnlyList<double> _auto = [];

        public IReadOnlyList<double> AutoChannelFrequencies => _auto;

        public event EventHandler? AutoChannelsChanged;

        public void SetAuto(params double[] hz)
        {
            _auto = hz;
            ReloadChannels();
        }

        public void ReloadChannels() => AutoChannelsChanged?.Invoke(this, EventArgs.Empty);

        public int Flushes => Volatile.Read(ref _flushes);

        /// <summary>Each block's time and length in pairs, in order.</summary>
        public ConcurrentQueue<(DateTimeOffset Time, int Pairs)> Blocks { get; } = new();

        public string Id => ModeId;

        public string DisplayName => "Probe";

        public ModeCategory Category => ModeCategory.Test;

        public string Description => "Test";

        public ChannelSpec Channel { get; } = new(0, 1000, 8000);

        public long SamplesSeen => Interlocked.Read(ref _samples);

        public int DecodersCreated => Volatile.Read(ref _created);

        /// <summary>When set, the mode refuses to start a decoder with this message.</summary>
        public volatile string? RefuseWith;

        public IChannelDecoder CreateDecoder(ChannelContext context)
        {
            if (RefuseWith is { } reason)
            {
                throw new InvalidOperationException(reason);
            }

            Interlocked.Increment(ref _created);
            return new Decoder(this, context);
        }

        private sealed class Decoder(ProbeMode owner, ChannelContext context) : IChannelDecoder
        {
            private bool _reported;

            public ChannelDecoderStats Stats => ChannelDecoderStats.Empty;

            public void Flush() => Interlocked.Increment(ref owner._flushes);

            public void Process(ReadOnlySpan<float> iq, DateTimeOffset time)
            {
                owner.Blocks.Enqueue((time, iq.Length / 2));
                Interlocked.Add(ref owner._samples, iq.Length / 2);
                if (!_reported)
                {
                    _reported = true;
                    context.Emit(new DecodedMessage(ModeId, time, context.FrequencyHz, context.Source,
                        $"rate {context.SampleRate}", []));
                }
            }

            public void Dispose()
            {
            }
        }
    }
}
