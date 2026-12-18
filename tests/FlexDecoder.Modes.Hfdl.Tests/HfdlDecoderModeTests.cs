using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Dsp;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Modes.Hfdl.Tests;

public sealed class HfdlDecoderModeTests : IDisposable
{
    private const double Rate = 12_000;

    /// <summary>A real squitter from ground station 4 (Agana), as in HfdlPduTests.</summary>
    private const string Squitter =
        "10845F5600000000000000000000001F000000005012400100020100005012000000000000002010FE283FFEF100FEFEFEFEFEFE00344001008F060000990100430800";
    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"fd-hfdl-{Guid.NewGuid():N}.json");
    private readonly JsonSettingsService _settings;

    public HfdlDecoderModeTests() =>
        _settings = new JsonSettingsService(_settingsPath, NullLogger<JsonSettingsService>.Instance);

    public void Dispose() => File.Delete(_settingsPath);

    private HfdlDecoderMode Mode() => new(new BuiltInGroundStationDirectory(), new AircraftTracker(), _settings);

    [Fact]
    public void Brings_every_ground_station_frequency_while_enabled()
    {
        var mode = Mode();
        var stations = new BuiltInGroundStationDirectory();
        Assert.Equal(stations.AllFrequenciesKhz.Count, mode.AutoChannelFrequencies.Count);
        Assert.Contains(13_276_000, mode.AutoChannelFrequencies);

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        _settings.Current.Hfdl.Enabled = false;
        mode.ReloadChannels();
        Assert.Equal(1, changed);
        Assert.Empty(mode.AutoChannelFrequencies);
    }

    [Fact]
    public async Task Decodes_a_burst_timed_from_the_runs_first_sample()
    {
        // A burst 1.5 s into the second run of samples: the first run (noise) is flushed, and the
        // burst must be timed from the second run's start, not the first's.
        var random = new Random(3);
        var hfdlMode = new HfdlMode(1200, false);
        var octets = new byte[hfdlMode.EncoderBits / 8];
        Convert.FromHexString(Squitter).CopyTo(octets, 0);
        var clean = HfdlBurstEncoder.Modulate(octets, hfdlMode);
        var lead = (int)(1.5 * Rate);
        var air = HfChannelSimulator.Apply(clean, Rate, HfChannelProfile.Awgn, HfChannelSimulator.MeanPower(clean), 12,
            8, lead, (int)(1 * Rate), random);
        var iq = new ChannelExtractor(Rate, ChannelExtractor.HfdlCarrierOffsetHz, 0).Process(air);
        var noise = new float[2 * (int)Rate];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = (float)(random.NextDouble() - 0.5) * 1e-3f;
        }

        var message = new TaskCompletionSource<DecodedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = Mode();
        var receptions = new System.Collections.Concurrent.ConcurrentQueue<HfdlReception>();
        mode.BurstDecoded += (_, r) => receptions.Enqueue(r);
        using var decoder = mode.CreateDecoder(new ChannelContext(13_276_000, Rate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                message.TrySetResult(m);
            }
        }));

        var firstRun = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        Feed(decoder, noise, firstRun);
        decoder.Flush();

        var secondRun = firstRun.AddMinutes(5);
        Feed(decoder, iq, secondRun);
        decoder.Flush();

        if (await Task.WhenAny(message.Task, Task.Delay(TimeSpan.FromSeconds(30))) != message.Task)
        {
            Assert.Fail($"No message: {decoder.Stats.Found} burst(s) found; synced: " +
                string.Join("; ", receptions.Select(r => r.Result.Failure ?? "decoded")));
        }

        var m = await message.Task;
        Assert.Equal("hfdl", m.ModeId);
        Assert.Equal(13_276_000, m.FrequencyHz);
        Assert.Equal("test", m.Source);
        Assert.Equal(1.5, (m.Time - secondRun).TotalSeconds, 0.05);
        Assert.Contains(m.Fields, f => f.Key == "Mode" && f.Value.StartsWith("1200 bps", StringComparison.Ordinal));
        Assert.Contains(m.Fields, f => f.Key == "Kind" && f.Value == "Squitter");
        Assert.Contains("0000  ", m.Raw);
        Assert.Equal(1, decoder.Stats.Decoded);
    }

    private static void Feed(IChannelDecoder decoder, float[] iq, DateTimeOffset start)
    {
        const int pairs = 256;
        for (var i = 0; i < iq.Length; i += 2 * pairs)
        {
            var n = Math.Min(2 * pairs, iq.Length - i);
            decoder.Process(iq.AsSpan(i, n), start + TimeSpan.FromSeconds(i / 2 / Rate));
        }
    }
}
