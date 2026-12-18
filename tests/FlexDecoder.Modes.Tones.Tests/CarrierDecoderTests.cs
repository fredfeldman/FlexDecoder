using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Modes.Tones;

namespace FlexDecoder.Modes.Tones.Tests;

public sealed class CarrierDecoderTests
{
    private const double Rate = 4000;

    private static float[] Signal(double seconds, double offsetHz, double amplitude, double noisePower, Random random, ref double phase)
    {
        var pairs = (int)(seconds * Rate);
        var iq = new float[pairs * 2];
        var sigma = Math.Sqrt(noisePower / 2);
        for (var n = 0; n < pairs; n++)
        {
            var g1 = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            var g2 = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            iq[2 * n] = (float)((amplitude * Math.Cos(phase)) + (sigma * g1));
            iq[(2 * n) + 1] = (float)((amplitude * Math.Sin(phase)) + (sigma * g2));
            phase += 2 * Math.PI * offsetHz / Rate;
        }

        return iq;
    }

    [Fact]
    public void Reports_carrier_on_with_offset_then_off()
    {
        var events = new List<DecodeEvent>();
        var mode = new CarrierMode();
        using var decoder = mode.CreateDecoder(new ChannelContext(5_000_000, Rate, "test", events.Add));
        var random = new Random(7);
        var phase = 0.0;
        var t = DateTimeOffset.UnixEpoch;

        decoder.Process(Signal(3, 0, 0, 1e-4, random, ref phase), t);
        Assert.Empty(events);

        decoder.Process(Signal(3, -420, 0.05, 1e-4, random, ref phase), t.AddSeconds(3));
        var on = Assert.IsType<DecodedMessage>(Assert.Single(events));
        Assert.Matches(@"^Carrier on at -4[12]\d Hz", on.Summary);
        Assert.True(on.SnrDb > 20);
        Assert.True(decoder.Stats.Synced);

        decoder.Process(Signal(6, 0, 0, 1e-4, random, ref phase), t.AddSeconds(6));
        Assert.Equal(2, events.Count);
        Assert.StartsWith("Carrier off", ((DecodedMessage)events[1]).Summary);
        Assert.False(decoder.Stats.Synced);
    }

    /// <summary>A carrier whose frequency (Hz) and amplitude follow functions of time, in white noise.</summary>
    private static float[] Carrier(double seconds, Func<double, double> hz, Func<double, double> amplitude, double noisePower, Random random)
    {
        var pairs = (int)(seconds * Rate);
        var iq = new float[pairs * 2];
        var sigma = Math.Sqrt(noisePower / 2);
        var phase = 0.0;
        for (var n = 0; n < pairs; n++)
        {
            var t = n / Rate;
            var g1 = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            var g2 = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            iq[2 * n] = (float)((amplitude(t) * Math.Cos(phase)) + (sigma * g1));
            iq[(2 * n) + 1] = (float)((amplitude(t) * Math.Sin(phase)) + (sigma * g2));
            phase += 2 * Math.PI * hz(t) / Rate;
        }

        return iq;
    }

    /// <summary>Feeds the signal in 0.25 s blocks, as a channel would, then noise long enough for the carrier to be called gone.</summary>
    private static void Run(IChannelDecoder decoder, float[] iq, Random random)
    {
        var t = DateTimeOffset.UnixEpoch;
        var block = (int)(0.25 * Rate) * 2;
        for (var i = 0; i < iq.Length; i += block, t = t.AddSeconds(0.25))
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block, iq.Length - i)), t);
        }

        var phase = 0.0;
        decoder.Process(Signal(6, 0, 0, 1e-4, random, ref phase), t);
    }

    private static double Hz(DecodedMessage m, string field) =>
        double.Parse(m.Fields.First(f => f.Key == field).Value.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Offset_is_measured_to_hundredths_of_a_hertz()
    {
        // 2 Hz FFT bins say "about −123 Hz"; the tracker must find −123.37 Hz.
        var events = new List<DecodeEvent>();
        var random = new Random(11);
        using var decoder = new CarrierMode().CreateDecoder(new ChannelContext(5_000_000, Rate, "test", events.Add));
        Run(decoder, Carrier(30, _ => -123.37, _ => 0.02, 1e-4, random), random);

        var messages = events.Cast<DecodedMessage>().ToList();
        var at = Assert.Single(messages, m => m.Summary.StartsWith("Carrier at", StringComparison.Ordinal));
        Assert.InRange(Hz(at, "Offset"), -123.42, -123.32);
        var off = Assert.Single(messages, m => m.Summary.StartsWith("Carrier off", StringComparison.Ordinal));
        Assert.InRange(Hz(off, "Offset"), -123.40, -123.34);
        Assert.InRange(Hz(off, "Drift"), -0.02, 0.02);
    }

    [Fact]
    public void Drift_is_measured_through_deep_fades()
    {
        // +0.6 Hz per minute for two minutes, fading to almost nothing every 8 s (as on HF).
        var events = new List<DecodeEvent>();
        var random = new Random(5);
        using var decoder = new CarrierMode().CreateDecoder(new ChannelContext(5_000_000, Rate, "test", events.Add));
        Run(decoder, Carrier(120, t => 250 + (0.01 * t), t => 0.03 * (0.05 + Math.Abs(Math.Sin(Math.PI * t / 8))), 1e-4, random), random);

        var off = Assert.Single(events.Cast<DecodedMessage>(), m => m.Summary.StartsWith("Carrier off", StringComparison.Ordinal));
        Assert.InRange(Hz(off, "Drift"), 0.55, 0.65);
        Assert.InRange(Hz(off, "Offset"), 250.5, 250.7);
    }

    [Fact]
    public void A_time_station_gives_the_receivers_frequency_error()
    {
        // Tuned to 10 MHz, the carrier appears 1.20 Hz high: the receive chain reads +0.12 ppm.
        var events = new List<DecodeEvent>();
        var random = new Random(2);
        var mode = new CarrierMode(new Frequencies([new KnownFrequency(10_000_000, CarrierMode.TimeSignalModeId, "WWV time signal", ModeCategory.Utility, 0, 1000)]));
        using var decoder = mode.CreateDecoder(new ChannelContext(10_000_000, Rate, "test", events.Add));
        Run(decoder, Carrier(20, _ => 1.2, _ => 0.02, 1e-4, random), random);

        var at = Assert.Single(events.Cast<DecodedMessage>(), m => m.Summary.StartsWith("Carrier at", StringComparison.Ordinal));
        Assert.Equal("WWV time signal", at.Fields.First(f => f.Key == "Station").Value);
        Assert.Matches(@"^\+1\.[12]\d Hz \(\+0\.12\d ppm\)$", at.Fields.First(f => f.Key == "Frequency error").Value);

        // Away from a listed station there is nothing to compare against.
        events.Clear();
        using var other = mode.CreateDecoder(new ChannelContext(7_000_000, Rate, "test", events.Add));
        Run(other, Carrier(20, _ => 1.2, _ => 0.02, 1e-4, random), random);
        Assert.DoesNotContain(events.Cast<DecodedMessage>().SelectMany(m => m.Fields), f => f.Key == "Frequency error");
    }

    private sealed class Frequencies(IReadOnlyList<KnownFrequency> all) : IFrequencyDatabase
    {
        public IReadOnlyList<KnownFrequency> All => all;

        public event EventHandler? Changed;

        public IReadOnlyList<KnownFrequency> Between(double lowHz, double highHz) => [.. all.Where(f => f.CentreHz >= lowHz && f.CentreHz <= highHz)];

        public void AddBookmark(KnownFrequency bookmark) => Changed?.Invoke(this, EventArgs.Empty);

        public bool RemoveBookmark(KnownFrequency bookmark) => false;

        public bool Learn(KnownFrequency frequency) => false;
    }

    [Fact]
    public void Noise_alone_reports_nothing()
    {
        var events = new List<DecodeEvent>();
        using var decoder = new CarrierMode().CreateDecoder(new ChannelContext(5_000_000, Rate, "test", events.Add));
        var random = new Random(3);
        var phase = 0.0;

        decoder.Process(Signal(30, 0, 0, 1e-4, random, ref phase), DateTimeOffset.UnixEpoch);

        Assert.Empty(events);
    }
}
