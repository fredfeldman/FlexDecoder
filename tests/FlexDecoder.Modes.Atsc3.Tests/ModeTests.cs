using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>The plug-in as the decoder engine runs it: channel cut out of a wide stream, messages and channels.</summary>
public sealed class ModeTests
{
    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    private static readonly BootstrapInfo Atsc = new(0, 0, 0, 3, 0, 0, 2, 27);

    private static List<DecodeEvent> Decode(float[] iq, double rate, Atsc3DecoderMode? mode = null, int block = 100_000)
    {
        mode ??= new Atsc3DecoderMode();
        var events = new List<DecodeEvent>();
        using var decoder = mode.CreateDecoder(new ChannelContext(557e6, rate, "test", events.Add));
        var start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < iq.Length; i += 2 * block)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(2 * block, iq.Length - i)), start + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return events;
    }

    [Theory]
    [InlineData(6_912_000)]
    [InlineData(8_000_000)]
    [InlineData(10_000_000)]
    public void Bootstraps_are_read_at_the_rates_of_wideband_sources(double rate)
    {
        var frames = Enumerable.Repeat(Atsc, 5).ToList();
        var iq = TestSignal.AddNoise(TestSignal.Resample(TestSignal.Shift(BootstrapModulator.Frames(frames, 0.05, 1), -4_321, Bootstrap.SampleRate), rate), 6, 2);

        var events = Decode(iq, rate);

        var message = Assert.Single(events.OfType<DecodedMessage>()); // the same bootstrap is reported once a minute
        Assert.Equal(Atsc3DecoderMode.ModeId, message.ModeId);
        Assert.StartsWith("ATSC 3.0 bootstrap 0.0, 6 MHz, 8K GI6_1536 Dx 4 L1-Basic mode 3", message.Summary);
        var fields = message.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("0.0 (ATSC 3.0)", fields["Bootstrap version"]);
        Assert.Equal("off (00)", fields["Emergency alert wake-up"]);
        Assert.Equal("200–250 ms after this bootstrap", fields["Next frame"]);
        Assert.Equal("6.912 MS/s (bsr_coefficient 2)", fields["Sample rate after bootstrap"]);
        Assert.Equal("27: 8K FFT, GI6_1536, Dx 4, L1-Basic mode 3 (QPSK, LDPC 3/15)", fields["Preamble structure"]);
        Assert.Equal("222.2 µs", fields["Guard interval"]);
        var offset = int.Parse(fields["Frequency offset"].Split(' ')[0]);
        Assert.InRange(offset, -4_321 - 40, -4_321 + 40);
        Assert.Contains(events.OfType<DecoderStatus>(), s => s.Text.StartsWith("ATSC 3.0 bootstrap 0.0 found"));
        Assert.InRange(message.Time, new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 16, 12, 0, 0, 1, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(6_912_000)]
    [InlineData(8_000_000)]
    [InlineData(10_000_000)]
    public void L1_signalling_is_read_after_each_bootstrap(double rate)
    {
        var info = TestFrames.Info(45); // 16K GI3_512 Dx 12, L1-Basic mode 1
        var frames = Enumerable.Range(0, 4).Select(i =>
        {
            var (basic, detail) = TestFrames.Signalling(info, 1, 3, plps: 3);
            detail.TimeSec = 2_000_000_000 + i; // only the time changes: one L1 report
            return (info, basic, detail);
        }).ToList();
        var iq = TestSignal.PreambleFrames(frames, 0.06, 4);
        iq = TestSignal.AddNoise(TestSignal.Resample(TestSignal.Shift(iq, 2_345, 6_912_000), 6_912_000, rate), 8, 5);

        var mode = new Atsc3DecoderMode();
        var l1 = new List<Atsc3L1Reception>();
        mode.L1Decoded += (_, r) => l1.Add(r);
        var messages = Decode(iq, rate, mode).OfType<DecodedMessage>().ToList();

        Assert.Equal(4, l1.Count);
        Assert.All(l1, r => Assert.NotNull(r.L1.Detail));
        Assert.Equal([2_000_000_000L, 2_000_000_001, 2_000_000_002, 2_000_000_003], l1.Select(r => r.L1.Detail!.TimeSec));
        var message = Assert.Single(messages, m => m.Summary.StartsWith("ATSC 3.0 L1"));
        Assert.Equal("ATSC 3.0 L1: BSID 0x1237, 1 subframe, 3 PLPs, LLS in PLP 0, first subframe 16K GI3_512 SP8_2 boost 4", message.Summary);
        var fields = message.Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.Equal("0x1237", fields["Broadcast stream ID"]);
        Assert.StartsWith("2000000000.123000000 s TAI (PTP); 2033-05-18 03:32:43.123 UTC", fields["Bootstrap sent at"]);
        Assert.Contains("carries LLS", fields["PLP 0"]);
        Assert.Equal("1 symbol, 16K GI3_512, pilots every 12 carriers", fields["Preamble"].Split(", carriers")[0]);
        Assert.InRange(message.Time, new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 16, 12, 0, 0, 1, TimeSpan.Zero));
    }

    [Fact]
    public void A_wake_up_is_reported_at_once_and_with_the_frame_count_and_period()
    {
        var wake = Atsc with { EaWakeUp1 = 1 };
        var frames = new[] { Atsc, Atsc, Atsc, wake, wake }.ToList();
        var iq = TestSignal.Resample(BootstrapModulator.Frames(frames, 0.05, 3), 6_912_000);

        var messages = Decode(iq, 6_912_000).OfType<DecodedMessage>().ToList();

        Assert.Equal(2, messages.Count);
        Assert.DoesNotContain("WAKE-UP", messages[0].Summary);
        Assert.EndsWith("EMERGENCY ALERT WAKE-UP 01", messages[1].Summary);
        var fields = messages[1].Fields.ToDictionary(f => f.Key, f => f.Value);
        Assert.StartsWith("ON (01): setting 1", fields["Emergency alert wake-up"]);
        Assert.Equal("3 since the last report", fields["Bootstraps"]);
        Assert.Equal("50.0 ms", fields["Frame period"]);
        Assert.InRange((messages[1].Time - messages[0].Time).TotalMilliseconds, 149.9, 150.1);
    }

    [Fact]
    public void Too_narrow_a_channel_is_refused()
    {
        var mode = new Atsc3DecoderMode();
        Assert.Throws<NotSupportedException>(() => mode.CreateDecoder(new ChannelContext(557e6, 2_400_000, "test", _ => { })));
    }

    [Fact]
    public void The_channel_spec_fits_a_6_mhz_channel_in_an_8_ms_s_stream()
    {
        var spec = new Atsc3DecoderMode().Channel;
        var extractor = new ChannelExtractor(8_000_000, 557_500_000, 557_000_000, spec.SignalOffsetHz, spec.PassbandHalfWidthHz, spec.TargetRate);
        Assert.Equal(8_000_000, extractor.OutputRate);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChannelExtractor(6_000_000, 557_000_000, 557_000_000, spec.SignalOffsetHz, spec.PassbandHalfWidthHz, spec.TargetRate));
    }

    [Fact]
    public void Channels_are_the_atsc3_bookmarks_while_switched_on()
    {
        var settings = new Settings();
        var db = new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings);
        var mode = new Atsc3DecoderMode(settings, db);
        Assert.True(settings.Current.Atsc3.Enabled);
        Assert.Empty(mode.AutoChannelFrequencies);

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        db.AddBookmark(new KnownFrequency(557_000_000, Atsc3DecoderMode.ModeId, "KXXX 27", ModeCategory.Broadcast, 0, 6_000_000, IsBookmark: true));
        Assert.Equal([557_000_000.0], mode.AutoChannelFrequencies);
        Assert.True(changed >= 1);

        settings.Current.Atsc3.Enabled = false;
        mode.ReloadChannels();
        Assert.Empty(mode.AutoChannelFrequencies);
        Assert.Empty(new Atsc3DecoderMode().AutoChannelFrequencies);
    }

    [Theory]
    [InlineData(6_912_000, 8, 9)]
    [InlineData(8_000_000, 96, 125)]
    [InlineData(10_000_000, 384, 625)]
    [InlineData(20_000_000 / 3.0, 576, 625)]
    public void Rates_convert_to_6_144_ms_s_exactly(double rate, int up, int down)
    {
        Assert.Equal((up, down), Atsc3ChannelDecoder.Ratio(Bootstrap.SampleRate / rate));
    }
}
