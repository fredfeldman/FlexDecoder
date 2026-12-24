using FlexDecoder.Simulation;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.Pactor;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Stanag;
using FlexDecoder.Modes.Ft8;
using FlexDecoder.Modes.Psk;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Modes.Tones;
using FlexDecoder.Modes.Tones.Cw;
using FlexDecoder.Modes.Wefax;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Identify.Tests;

/// <summary>The identifier with every installed mode, and synthetic captures to run it on.</summary>
public sealed class Harness
{
    public Harness()
    {
        var settings = new JsonSettingsService(Path.Combine(Path.GetTempPath(), $"fdid-{Guid.NewGuid():N}.json"), NullLogger<JsonSettingsService>.Instance);
        var stations = new BuiltInGroundStationDirectory();
        Frequencies = new FrequencyDatabase(stations, settings);
        Modes =
        [
            new HfdlDecoderMode(stations, new AircraftTracker(), settings),
            new AleDecoderMode(settings),
            new NavtexDecoderMode(settings),
            new SitorBDecoderMode(settings, Frequencies),
            new DscDecoderMode(settings),
            new RttyDecoderMode(),
            new PactorDecoderMode(),
            new Pactor3DecoderMode(),
            new WefaxDecoderMode(settings, Frequencies, Path.Combine(Path.GetTempPath(), "fdid-images")),
            new PskDecoderMode(settings, Frequencies),
            new Ft8DecoderMode(settings, Frequencies),
            new Ft4DecoderMode(settings, Frequencies),
            new Stanag4285DecoderMode(),
            new MilStd110ADecoderMode(),
            new Ale3GDecoderMode(),
            new AprsDecoderMode(),
            new CwDecoderMode(settings, Frequencies),
            new CarrierMode(),
        ];
        Identifier = new SignalIdentifier(new SignatureDatabase(Modes), Frequencies, Modes);
    }

    public IFrequencyDatabase Frequencies { get; }

    public IReadOnlyList<IDecoderMode> Modes { get; }

    public SignalIdentifier Identifier { get; }

    /// <summary>A capture 24 kHz wide holding the signal at an offset, through the channel, SNR in 3 kHz.</summary>
    public static SignalCapture Capture(SyntheticSignal signal, HfChannelProfile profile, double snrDb, int seed)
    {
        var random = new Random(seed);
        var offset = signal.Type == "drm" ? 300 : (random.Next(2) == 0 ? -1 : 1) * (2500 + random.Next(2500));
        var onPower = OnPower(signal.Iq);
        var air = HfChannelSimulator.Apply(signal.Iq, SyntheticSignals.Rate, profile, onPower, snrDb, offset, 0, 0, random);
        for (var i = 0; i < air.Length; i++)
        {
            air[i] *= 0.05f;
        }

        return new SignalCapture(air, SyntheticSignals.Rate, signal.CentreHz - offset, new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero), "synthetic");
    }

    /// <summary>Mean power while the signal is on (bursty signals are quoted by their burst power).</summary>
    private static double OnPower(float[] iq)
    {
        double sum = 0;
        long on = 0;
        for (var i = 0; i < iq.Length / 2; i++)
        {
            var p = ((double)iq[2 * i] * iq[2 * i]) + ((double)iq[(2 * i) + 1] * iq[(2 * i) + 1]);
            if (p > 1e-6)
            {
                sum += p;
                on++;
            }
        }

        return on == 0 ? 1 : sum / on;
    }

    /// <summary>Detects, picks the region holding the true centre, identifies it.</summary>
    public Identification? Run(SignalCapture capture, double trueCentreHz, bool probe = true)
    {
        var region = Identifier.Detect(capture)
            .Where(r => r.LowHz - 100 <= trueCentreHz && r.HighHz + 100 >= trueCentreHz)
            .OrderByDescending(r => r.SnrDb)
            .FirstOrDefault();
        return region is null ? null : Identifier.Identify(capture, region.LowHz, region.HighHz, probe);
    }
}
