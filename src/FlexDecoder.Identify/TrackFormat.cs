using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Identify;

/// <summary>Writes a tracked signal's format (a signature) from what was measured on it.</summary>
public static class TrackFormat
{
    /// <summary>A format for one hearing: its width, modulation, and whatever rates, tones and timing stood out clearly.</summary>
    public static SignalSignature FromFeatures(SignalFeatures f, string id, string name)
    {
        var modulation = ModulationOf(f);
        var bursty = Bursty(f);
        return new SignalSignature(
            id,
            name,
            null,
            ModeCategory.Utility,
            modulation,
            Around(f.BandwidthHz, 0.2),
            SymbolRates: RateOf(f, modulation) is { } rate ? [Round(rate)] : null,
            ShiftHz: ShiftOf(f, modulation) is { } shift ? [Math.Round(shift)] : null,
            Tones: TonesOf(f, modulation)?.Tones,
            ToneSpacingHz: TonesOf(f, modulation)?.SpacingHz is { } spacing ? Math.Round(spacing, 1) : null,
            PskOrder: modulation == Modulation.Psk && f.PskOrder is { } order ? [order] : null,
            Timing: bursty ? SignalTiming.Bursty : f.DutyCycle >= 0.92 ? SignalTiming.Continuous : SignalTiming.Any,
            BurstSeconds: bursty && f.BurstSeconds is { } b ? Around(b, 0.3) : null,
            RepeatMs: RepeatOf(f) is { } repeat ? Math.Round(repeat, 1) : null);
    }

    /// <summary>
    /// A format for many hearings: the widths they span, the modulation most of them showed, and
    /// the median of each rate, shift and burst length that at least half of them showed clearly.
    /// Name, notes, category and frequencies are kept from <paramref name="current"/>.
    /// </summary>
    public static SignalSignature FromSightings(IReadOnlyList<Sighting> sightings, SignalSignature current)
    {
        var formats = sightings.Select(s => (Features: s.Features, Format: FromFeatures(s.Features, current.Id, current.Name))).ToList();
        var half = (formats.Count + 1) / 2;
        var modulation = formats.GroupBy(x => x.Format.Modulation).OrderByDescending(g => g.Count()).First().Key;
        var same = formats.Where(x => x.Format.Modulation == modulation).Select(x => x.Format).ToList();

        double? Median(Func<SignalSignature, double?> pick)
        {
            var values = same.Select(pick).OfType<double>().Order().ToList();
            return values.Count >= Math.Max(1, (same.Count + 1) / 2) ? values[values.Count / 2] : null;
        }

        var widths = formats.Select(x => x.Features.BandwidthHz).Order().ToList();
        var bursty = formats.Count(x => x.Format.Timing == SignalTiming.Bursty) >= half;
        var continuous = formats.Count(x => x.Format.Timing == SignalTiming.Continuous) >= half;
        var bursts = formats.Select(x => x.Features.BurstSeconds).OfType<double>().Order().ToList();
        var tones = same.Select(x => x.Tones).OfType<int>().GroupBy(t => t).OrderByDescending(g => g.Count()).FirstOrDefault();
        var order = same.Select(x => x.PskOrder?.FirstOrDefault()).OfType<int>().GroupBy(o => o).OrderByDescending(g => g.Count()).FirstOrDefault();

        return current with
        {
            ModeId = null,
            Modulation = modulation,
            BandwidthHz = new ValueRange(Math.Round(widths[0] * 0.85), Math.Round(widths[^1] * 1.15)),
            SymbolRates = Median(x => x.SymbolRates?.FirstOrDefault()) is { } rate ? [rate] : null,
            ShiftHz = Median(x => x.ShiftHz?.FirstOrDefault()) is { } shift ? [shift] : null,
            Tones = tones is not null && tones.Count() >= Math.Max(1, (same.Count + 1) / 2) ? tones.Key : null,
            ToneSpacingHz = tones is not null ? Median(x => x.ToneSpacingHz) : null,
            PskOrder = modulation == Modulation.Psk && order is not null ? [order.Key] : null,
            Timing = bursty ? SignalTiming.Bursty : continuous ? SignalTiming.Continuous : SignalTiming.Any,
            BurstSeconds = bursty && bursts.Count > 0 ? new ValueRange(Math.Round(bursts[0] * 0.7, 2), Math.Round(bursts[^1] * 1.3, 2)) : null,
            RepeatMs = Median(x => x.RepeatMs),
        };
    }

    /// <summary>The modulation the measurements point to most strongly.</summary>
    public static Modulation ModulationOf(SignalFeatures f) =>
        Classifier.ModulationEvidence(f).MaxBy(e => e.Value).Key;

    private static bool Bursty(SignalFeatures f) => f.DutyCycle < 0.9 && f.Bursts >= 2;

    private static double? RateOf(SignalFeatures f, Modulation modulation)
    {
        var line = modulation switch
        {
            Modulation.Fsk or Modulation.Mfsk => f.FrequencyRate,
            Modulation.Psk or Modulation.ParallelTone => new[] { f.EnvelopeRate, f.FrequencyRate }.Where(l => l is not null).MaxBy(l => l!.StrengthDb),
            _ => null,
        };
        return line is { Clear: true } ? line.Value : null;
    }

    private static double? ShiftOf(SignalFeatures f, Modulation modulation) =>
        modulation == Modulation.Fsk && f.FrequencyLevels == 2 ? f.LevelSpacingHz : null;

    private static (int Tones, double? SpacingHz)? TonesOf(SignalFeatures f, Modulation modulation) => modulation switch
    {
        Modulation.Mfsk when f.FrequencyLevels >= 3 => (f.FrequencyLevels, f.LevelSpacingHz ?? f.CombSpacingHz),
        Modulation.Mfsk when f.CombTones >= 3 => (f.CombTones, f.CombSpacingHz),
        Modulation.ParallelTone when f.CombTones >= 2 => (f.CombTones, f.CombSpacingHz),
        _ => null,
    };

    private static double? RepeatOf(SignalFeatures f) => f.Repeat is { } r && f.RepeatStrength >= 0.1 ? r : null;

    private static ValueRange Around(double value, double slack) =>
        new(Math.Round(value * (1 - slack), value < 10 ? 2 : 0), Math.Round(value * (1 + slack), value < 10 ? 2 : 0));

    /// <summary>Rates to 0.01 Bd below 100 Bd, else to 1 Bd.</summary>
    private static double Round(double rate) => rate < 100 ? Math.Round(rate, 2) : Math.Round(rate);
}
