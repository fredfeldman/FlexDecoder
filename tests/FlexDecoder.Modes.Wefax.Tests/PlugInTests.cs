using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Modes.Wefax.Tests;

public sealed class PlugInTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 14, 30, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fd-wefax-{Guid.NewGuid():N}");
    private readonly JsonSettingsService _settings;
    private readonly WefaxDecoderMode _mode;

    public PlugInTests()
    {
        Directory.CreateDirectory(_dir);
        _settings = new JsonSettingsService(Path.Combine(_dir, "settings.json"), NullLogger<JsonSettingsService>.Instance);
        _mode = new WefaxDecoderMode(_settings, new Stations(), Path.Combine(_dir, "Images"));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Stations : IFrequencyDatabase
    {
        public IReadOnlyList<KnownFrequency> All { get; } =
        [
            new(7_880_000, "wefax", "DWD Pinneberg (DDK3)", ModeCategory.Weather, 0, 1000),
            new(8_414_500, "dsc", "DSC", ModeCategory.Maritime, 0, 300),
        ];

        public event EventHandler? Changed { add { } remove { } }

        public IReadOnlyList<KnownFrequency> Between(double lowHz, double highHz) => [.. All.Where(f => f.CentreHz >= lowHz && f.CentreHz <= highHz)];

        public void AddBookmark(KnownFrequency bookmark) { }

        public bool RemoveBookmark(KnownFrequency bookmark) => false;

        public bool Learn(KnownFrequency frequency) => false;
    }

    private List<DecodeEvent> Run(float[] iq, Action<IChannelDecoder>? before = null)
    {
        var events = new List<DecodeEvent>();
        using var decoder = _mode.CreateDecoder(new ChannelContext(7_880_000, WefaxTests.Rate, "test", events.Add));
        before?.Invoke(decoder);
        const int block = 2000;
        for (var i = 0; i < iq.Length; i += block * 2)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block * 2, iq.Length - i)), Start + TimeSpan.FromSeconds(i / 2 / WefaxTests.Rate));
        }

        decoder.Flush();
        return events;
    }

    [Fact]
    public void Only_wefax_stations_are_channels_and_the_switch_works()
    {
        Assert.Equal([7_880_000], _mode.AutoChannelFrequencies);
        _settings.Current.Wefax.Enabled = false;
        Assert.Empty(_mode.AutoChannelFrequencies);
    }

    [Fact]
    public void Chart_is_saved_and_reported()
    {
        var chart = WefaxTests.Chart(1809, 60);
        var lines = 0;
        WefaxChart? finished = null;
        _mode.LineReceived += (_, _) => lines++;
        _mode.ChartFinished += (_, c) => finished = c;

        var events = Run(WefaxEncoder.Encode(chart, WefaxTests.Rate));

        Assert.Contains(events, e => e is DecoderStatus s && s.Text.StartsWith("Chart started (start tone, 120 lpm, IOC 576, phasing)"));
        var m = Assert.Single(events.OfType<DecodedMessage>());
        Assert.True(m.Summary.StartsWith("DWD Pinneberg (DDK3): chart 1809×", StringComparison.Ordinal), m.Summary);
        Assert.NotNull(finished);
        Assert.True(File.Exists(finished.Path));
        Assert.Equal("wefax-20261209-143007Z-7880kHz.png", Path.GetFileName(finished.Path));
        Assert.InRange(lines, 60, 66);
    }

    [Fact]
    public void Chart_is_reported_as_image_events_through_the_engine()
    {
        var events = Run(WefaxEncoder.Encode(WefaxTests.Chart(1809, 60), WefaxTests.Rate));

        var images = events.OfType<DecodedImage>().ToList();
        Assert.Equal(ImagePhase.Started, images[0].Phase);
        Assert.Equal(ImagePhase.Finished, images[^1].Phase);
        Assert.Single(images, i => i.Phase == ImagePhase.Started);
        Assert.Single(images, i => i.Phase == ImagePhase.Finished);
        Assert.All(images, i => Assert.Equal("wefax-7880000-20261209T143007Z", i.ImageId));
        Assert.All(images, i => Assert.Equal("DWD Pinneberg (DDK3)", i.Title));

        var lines = images.Where(i => i.Phase == ImagePhase.Line).ToList();
        Assert.InRange(lines.Count, 60, 66);
        Assert.All(lines, l => Assert.Equal(l.Width, l.Pixels!.Length));
        Assert.Equal(Enumerable.Range(1, lines.Count), lines.Select(l => l.Lines));

        var finished = images[^1];
        Assert.True(File.Exists(finished.Path));
        // The stop tone's lines were streamed but are trimmed from the saved chart.
        Assert.InRange(finished.Lines, 55, lines.Count);
    }

    [Fact]
    public void Probes_report_no_image_events()
    {
        var events = new List<DecodeEvent>();
        using (var decoder = _mode.CreateDecoder(new ChannelContext(7_880_000, WefaxTests.Rate, "test", events.Add, IsProbe: true)))
        {
            var iq = WefaxEncoder.Encode(WefaxTests.Chart(1809, 20), WefaxTests.Rate);
            decoder.Process(iq, Start);
            decoder.Flush();
        }

        Assert.Empty(events.OfType<DecodedImage>());
    }

    [Fact]
    public void Manual_start_and_stop_through_the_mode()
    {
        var chart = WefaxTests.Chart(1809, 40);
        var iq = WefaxEncoder.Encode(chart, WefaxTests.Rate, startTone: false, phasingSeconds: 0, stopTone: false, leadSeconds: 0, tailSeconds: 0);

        var events = Run(iq, _ => Assert.True(_mode.StartNow(new WefaxChannelKey("test", 7_880_000))));

        var m = Assert.Single(events.OfType<DecodedMessage>());
        Assert.Contains(m.Fields, f => f.Key == "Started by" && f.Value == "manual");
        Assert.Empty(_mode.ActiveChannels);
    }
}
