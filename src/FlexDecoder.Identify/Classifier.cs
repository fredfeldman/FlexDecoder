using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;

namespace FlexDecoder.Identify;

/// <summary>One line of the "why" table: a feature as measured against what a signature expects.</summary>
/// <param name="Fit">0 (contradicts) to 1 (matches).</param>
public sealed record FeatureCheck(string Feature, string Measured, string Expected, double Fit);

/// <summary>A signal type the signal might be.</summary>
/// <param name="Match">Weighted geometric mean of the feature fits (0–1).</param>
/// <param name="Confidence">Share of the belief among all candidates (0–1).</param>
/// <param name="Probe">Result of a trial decode with the candidate's mode, if one was run.</param>
public sealed record Candidate(SignalSignature Signature, double Match, double Confidence, IReadOnlyList<FeatureCheck> Checks, ProbeResult? Probe = null);

/// <summary>Scores every signature against the measured features and the frequency it was heard on.</summary>
public static class Classifier
{
    private const double FloorFit = 0.03;
    private const double Sharpening = 6;

    /// <param name="known">Known frequencies near the signal (from the frequency database).</param>
    /// <param name="modesWithFrequencies">Mode ids that have any known frequencies: a signal of such a mode is expected on one of them.</param>
    public static IReadOnlyList<Candidate> Rank(SignalFeatures features, IEnumerable<SignalSignature> signatures,
        IReadOnlyList<KnownFrequency> known, IReadOnlySet<string> modesWithFrequencies)
    {
        var evidence = ModulationEvidence(features);
        var scored = signatures.Select(s =>
        {
            var checks = Checks(features, s, evidence, known, modesWithFrequencies);
            var weights = checks.Sum(c => c.Weight);
            var logSum = checks.Sum(c => c.Weight * Math.Log(Math.Max(FloorFit, c.Check.Fit)));
            return (Signature: s, Match: Math.Exp(logSum / weights), Checks: checks.Select(c => c.Check).ToList());
        }).ToList();

        var total = scored.Sum(c => Math.Pow(c.Match, Sharpening));
        return [.. scored
            .Select(c => new Candidate(c.Signature, c.Match, total > 0 ? Math.Pow(c.Match, Sharpening) / total : 0, c.Checks))
            .OrderByDescending(c => c.Match)];
    }

    /// <summary>How strongly the features point to each kind of modulation (0–1 each, not normalised).</summary>
    public static IReadOnlyDictionary<Modulation, double> ModulationEvidence(SignalFeatures f)
    {
        var cv = f.EnvelopeCv;
        var bw = f.BandwidthHz;
        var constant = Fall(cv, 0.2, 0.38);
        var sharp = Rise(f.LevelSharpness, 0.1, 0.45);
        var fskRate = f.FrequencyRate?.StrengthDb ?? 0;
        var pskRate = f.EnvelopeRate?.StrengthDb ?? 0;
        var lines = Math.Max(fskRate, pskRate);
        // A line is a PSK symbol rate only where one fits the bandwidth (rate ≈ bandwidth / (1 + roll-off)).
        // Phase jumps show in the envelope and in the instantaneous frequency alike.
        bool FitsPsk(SpectralLine? l) => l is { } x && x.Value >= 0.35 * bw && x.Value <= 1.2 * bw;
        var pskRateDb = Math.Max(FitsPsk(f.EnvelopeRate) ? pskRate : 0, FitsPsk(f.FrequencyRate) && f.FrequencyLevels <= 1 ? fskRate : 0);
        var pskLine = Math.Max(Rise(f.PskOrderStrengthDb, 25, 35), Rise(pskRateDb, 8, 15));
        var picture = f.Repeat is >= 200 and <= 1100 ? Rise(f.RepeatStrength, 0.2, 0.4) : 0;
        var fskClear = (f.FrequencyLevels == 2 ? 1 : 0) * Rise(f.LevelSharpness, 0.3, 0.6) * Rise(fskRate, 8, 14);
        var cpRepeat = f.Repeat is >= 5 and <= 40 ? Rise(f.RepeatStrength, 0.03, 0.1) : 0;
        // A clear row of tones (6 dB over the gaps), at least two of them.
        var comb = Rise(f.CombStrength, 0.45, 0.8) * Rise(f.CombTones, 1.5, 2.5);
        // Most of the power in tones that never change. Several of them beat against each other;
        // two that never sound together (a constant envelope) are FSK, not spurs.
        // (Tones closer than the 25 Hz analysis bins, as FT8's, look steady too: those dwell on several levels.)
        // Many tones in a row: not a single carrier.
        var manyTones = comb * Rise(f.CombTones, 3.5, 6);
        // A row of tones measured sounding several at once (MFSK reads about 1).
        var chord = comb * Rise(f.CombTones, 2.5, 4.5) * Rise(f.TonesAtOnce ?? 0, 1.5, 2.0);
        // Many tones on one symbol clock whose spectra run together (PACTOR-III's 18 tones at 100 Bd,
        // 120 Hz apart, shaped): no row of tones shows, but the envelope keeps a strong line at a
        // symbol rate far below the width, which a single carrier of that width cannot have
        // (its rate is about its width). OFDM's guard interval and speech's syllables rule it out.
        var slowClock = f.EnvelopeRate is { } clock && clock.Value >= 0.02 * bw && clock.Value <= 0.15 * bw
            ? Rise(clock.StrengthDb, 14, 22) * Rise(bw, 800, 1200) * Fall(f.Syllabic, 0.3, 0.5) * (1 - cpRepeat)
            : 0;
        var steady = Rise(f.SteadyToneFraction, 0.55, 0.8) * (f.SteadyTones <= 1 ? 1 : Rise(cv, 0.2, 0.35)) * Fall(f.FrequencyLevels, 2.5, 3.5);
        // Gaussian noise: a Rayleigh envelope (cv ≈ 0.5), no syllables, and no line, repeat, comb or tone.
        // (Weak noise reads lower, cv ≈ 0.3, once the noise correction has taken its share.)
        var gaussian = Rise(cv, 0.22, 0.32) * Fall(cv, 0.65, 0.8) * Fall(f.Syllabic, 0.2, 0.4) * Fall(lines, 12, 17)
            * (1 - cpRepeat) * (1 - picture) * Fall(f.PskOrderStrengthDb, 20, 30) * (1 - comb);
        // Impulses (power-line buzz, ignition, switching): a spiky envelope, often with a line at the pulse rate.
        var impulsive = Rise(cv, 0.95, 1.3) * Fall(f.Syllabic, 0.3, 0.5) * Fall(f.PskOrderStrengthDb, 20, 30);
        var noise = Math.Max(gaussian, impulsive) * Fall(f.SteadyToneFraction, 0.3, 0.6) * Rise(bw, 150, 400);

        // Radar: a sweep or a pulse repeating tens to hundreds of times a second, far wider than
        // that rate (a data signal's symbol rate is near its width). A sweep runs evenly across
        // the band under a constant envelope (frequency spread about width/√12) and puts a strong
        // line in the frequency at the sweep rate; pulses put one in the envelope at the pulse
        // rate. Either way the waveform itself repeats at that period, which impulsive noise
        // (power-line buzz, whose pulses come at random phases) does not.
        double RadarLine(SpectralLine? l)
        {
            if (l is not { } x || x.Value < 5 || x.Value > 500 || x.Value > 0.02 * bw)
            {
                return 0;
            }

            var period = 1000 / x.Value;
            var coherent = f.RepeatPeriods.Where(p => Math.Abs(p.Ms - period) <= 0.03 * period).Select(p => p.Strength).DefaultIfEmpty(0).Max();
            return Rise(x.StrengthDb, 25, 40) * Rise(coherent, 0.2, 0.4);
        }

        var wide = Rise(bw, 1500, 3000);
        var sweep = constant * Rise(f.FrequencySpreadHz / Math.Max(1, bw), 0.18, 0.24) * RadarLine(f.FrequencyRate) * wide;
        var pulsed = Rise(cv, 0.6, 0.8) * RadarLine(f.EnvelopeRate) * Fall(f.Syllabic, 0.2, 0.4) * wide;
        var notRadar = 1 - Math.Max(sweep, pulsed);

        return new Dictionary<Modulation, double>
        {
            [Modulation.RadarSweep] = sweep,
            [Modulation.RadarPulse] = pulsed,
            [Modulation.Carrier] = Math.Max(Fall(bw, 15, 30) * constant, steady) * Rise(f.DutyCycle, 0.6, 0.9),
            [Modulation.Ook] = Fall(bw, 150, 300) * Rise(f.Bursts, 3, 8) * Fall(f.BurstSeconds ?? 9, 0.5, 1.2) * Fall(f.DutyCycle, 0.88, 0.97),
            [Modulation.Fsk] = constant * (f.FrequencyLevels == 2 ? 1 : f.FrequencyLevels == 3 ? 0.4 : 0.05) * sharp * Rise(bw, 25, 60)
                * (0.4 + (0.6 * Rise(fskRate, 6, 12))),
            // One tone at a time: clear levels in the instantaneous frequency or, when fading blurs
            // them, a row of tones in the spectrum under a steady envelope, sounding one at a time.
            [Modulation.Mfsk] = Math.Max(constant * (f.FrequencyLevels >= 4 ? 1 : f.FrequencyLevels == 3 ? 0.5 : 0.05) * sharp,
                comb * Rise(f.CombTones, 2.5, 4.5) * Fall(cv, 0.4, 0.55) * (1 - chord)),
            [Modulation.Fm] = Math.Max(constant * Rise(f.FrequencySpreadHz, 80, 200) * (1 - fskClear) * (1 - pskLine)
                * Fall(f.FrequencyLevels, 3.5, 5.5), constant * picture) * notRadar,
            [Modulation.Psk] = pskLine * Fall(cv, 0.7, 0.95) * Fall(f.FrequencyLevels, 2.5, 3.5) * (1 - (0.7 * manyTones)) * notRadar,
            [Modulation.Ofdm] = Rise(cv, 0.35, 0.5) * Rise(bw, 2000, 4000) * (0.3 + (0.7 * cpRepeat)) * Fall(lines, 10, 16) * (1 - (0.7 * comb)) * notRadar,
            // Tones side by side beat against each other (envelope varies), but less than speech does.
            // A row seen sounding several tones at once needs no beating: steady keyed tones (a chord)
            // hardly beat, so their envelope is as steady as MFSK's.
            [Modulation.ParallelTone] = Math.Max(Math.Max(comb, slowClock) * Rise(cv, 0.3, 0.45), chord) * Fall(cv, 0.8, 0.95) * Fall(f.FrequencyLevels, 2.5, 4)
                * (1 - (0.5 * cpRepeat * Fall(f.CombTones, 6, 10))) * notRadar,
            // Speech comes in syllables: noise of the same width and envelope does not.
            // (Steady voiced pitch can beat into an envelope line up to about 20 dB; marked syllables
            // outweigh it. A data modem's symbol line is stronger still, so the override stops there.)
            [Modulation.Analog] = Rise(cv, 0.35, 0.55) * Math.Max(Fall(lines, 14, 20), Rise(f.Syllabic, 0.5, 0.8) * Fall(lines, 22, 26)) * Rise(bw, 800, 1500) * Fall(f.PskOrderStrengthDb, 25, 35)
                * (1 - (0.6 * comb * Fall(cv, 0.7, 0.85))) * Rise(f.Syllabic, 0.2, 0.4) * (1 - steady),
            [Modulation.Noise] = noise * notRadar,
        };
    }

    private static List<(double Weight, FeatureCheck Check)> Checks(SignalFeatures f, SignalSignature s,
        IReadOnlyDictionary<Modulation, double> evidence, IReadOnlyList<KnownFrequency> known, IReadOnlySet<string> modesWithFrequencies)
    {
        var checks = new List<(double, FeatureCheck)>
        {
            (3, new FeatureCheck("Bandwidth", Hz(f.BandwidthHz), $"{s.BandwidthHz} Hz", BandFit(f.BandwidthHz, s.BandwidthHz))),
            (4, new FeatureCheck("Modulation", Strongest(evidence), s.Modulation.ToString(), evidence[s.Modulation])),
        };

        if (s.SymbolRates is { Length: > 0 } rates)
        {
            // PSK: the envelope or the frequency line, whichever is nearer a listed rate.
            var line = s.Modulation is not (Modulation.Psk or Modulation.ParallelTone) ? f.FrequencyRate
                : new[] { f.EnvelopeRate, f.FrequencyRate }.Where(l => l is { StrengthDb: >= 8 })
                    .OrderBy(l => rates.Min(r => Math.Abs(l!.Value - r) / r)).FirstOrDefault() ?? f.EnvelopeRate;
            double fit;
            string measured;
            if (line is { StrengthDb: >= 8 })
            {
                var best = rates.Max(r => Gauss(line.Value, r, (0.03 * r) + 0.3));
                fit = best > 0.2 ? best : line.StrengthDb >= 12 ? 0.08 : 0.3;
                measured = $"{line.Value:0.##} Bd ({line.StrengthDb:0} dB line)";
            }
            else
            {
                fit = 0.35;
                measured = "no clear line";
            }

            checks.Add((3, new FeatureCheck("Symbol rate", measured, string.Join(" / ", rates.Select(r => $"{r:0.##}")) + " Bd", fit)));
        }

        if (s.ShiftHz is { Length: > 0 } shifts)
        {
            var measured = f.FrequencyLevels == 2 ? f.LevelSpacingHz : null;
            var fit = measured is { } m ? shifts.Max(x => Gauss(m, x, (0.15 * x) + 10)) : 0.4;
            checks.Add((2, new FeatureCheck("Shift", measured is { } v ? Hz(v) : "not two tones", string.Join(" / ", shifts.Select(Hz)), fit)));
        }

        if (s.Tones is { } parallel && s.Modulation == Modulation.ParallelTone)
        {
            // Side-by-side tones: counted in the spectrum, not in the instantaneous frequency.
            var fit = Math.Exp(-Math.Abs(f.CombTones - parallel) / Math.Max(2, 0.3 * parallel));
            if (s.ToneSpacingHz is { } spacing)
            {
                fit *= f.CombSpacingHz is { } measured ? Math.Sqrt(Gauss(measured, spacing, (0.08 * spacing) + 3)) : 0.5;

                // Tones too close for their keying run together and show no row: the width still
                // tells how many there are (each tone takes one spacing).
                if (f.CombTones < 2)
                {
                    fit = Math.Max(fit, 0.7 * Gauss(f.BandwidthHz / spacing, parallel, (0.15 * parallel) + 1));
                }
            }

            checks.Add((2, new FeatureCheck("Tones", f.CombSpacingHz is { } sp ? $"{f.CombTones}, {sp:0} Hz apart" : "no row of tones",
                $"{parallel}" + (s.ToneSpacingHz is { } e ? $", {e:0.##} Hz apart" : ""), fit)));
        }
        else if (s.Tones is { } tones)
        {
            var fit = Math.Exp(-Math.Abs(f.FrequencyLevels - tones) / 1.5);
            if (s.ToneSpacingHz is { } spacing && f.LevelSpacingHz is { } measuredSpacing)
            {
                fit *= Math.Sqrt(Gauss(measuredSpacing, spacing, (0.2 * spacing) + 2));
            }

            // Fading blurs the levels; the tones still stand in a row in the spectrum.
            if (s.ToneSpacingHz is { } rowSpacing && f.CombSpacingHz is { } combSpacing && f.CombTones >= 3)
            {
                fit = Math.Max(fit, Rise(f.CombStrength, 0.45, 0.8) * Math.Exp(-Math.Abs(f.CombTones - tones) / 1.5)
                    * Math.Sqrt(Gauss(combSpacing, rowSpacing, (0.08 * rowSpacing) + 3)));
            }

            checks.Add((2, new FeatureCheck("Tones", $"{f.FrequencyLevels}" + (f.LevelSpacingHz is { } sp ? $", {sp:0} Hz apart" : ""),
                $"{tones}" + (s.ToneSpacingHz is { } e ? $", {e:0.##} Hz apart" : ""), fit)));
        }

        if (s.PskOrder is { Length: > 0 } orders)
        {
            var fit = f.PskOrder is { } o ? (orders.Contains(o) ? 1 : 0.3) : 0.5;
            checks.Add((1, new FeatureCheck("PSK order", f.PskOrder is { } po ? $"{po}-PSK line" : "no line",
                string.Join(" / ", orders.Select(o => $"{o}-PSK")), fit)));
        }

        // Envelope statistics: the fourth-order cumulant tells a constant envelope, PSK, many
        // tones or OFDM (Gaussian-like) and speech (peaky) apart, and fading does not move it much.
        if (f.Cumulant42 is { } c42 && Cumulant42Ranges(s.Modulation) is { } expected)
        {
            var distance = expected.Min(r => c42 < r.Min ? r.Min - c42 : c42 > r.Max ? c42 - r.Max : 0);
            checks.Add((2, new FeatureCheck("Envelope (C42)", $"{c42:0.00}", string.Join(" or ", expected.Select(Range)), Gauss(distance, 0, 0.25))));
        }

        if (s.Timing != SignalTiming.Any)
        {
            var bursty = f.DutyCycle < 0.9 && f.Bursts >= 1;
            var fit = s.Timing == SignalTiming.Continuous ? Rise(f.DutyCycle, 0.6, 0.92) : bursty ? 1 : 0.25;
            checks.Add((1.5, new FeatureCheck("Timing", $"on {f.DutyCycle:P0}, {f.Bursts} burst(s)", s.Timing.ToString().ToLowerInvariant(), fit)));
        }

        if (s.BurstSeconds is { } burst)
        {
            var fit = f.BurstSeconds is { } b ? BandFit(b, burst, slack: 0.3, width: 0.5) : 0.5;
            checks.Add((2, new FeatureCheck("Burst length", f.BurstSeconds is { } m ? $"{m:0.00} s" : "–", $"{burst} s", fit)));
        }

        if (s.RepeatMs is { } repeat)
        {
            var periods = f.RepeatPeriods.Count > 0 || f.Repeat is not { } single
                ? f.RepeatPeriods
                : [new RepeatPeriod(single, f.RepeatStrength)];
            var wanted = new[] { repeat }.Concat(s.AlsoRepeatMs ?? []).ToList();

            // The first period may show as a multiple (or half) of itself, for part credit: a
            // signal repeating at that multiple is only consistent with the period, and a
            // signature with the period itself should win (a 5 ms sounder against a 25 ms
            // radar). The further ones must be found as themselves: they are there to tell a
            // header-and-body signal from one with the body alone, whose multiples would match
            // anything.
            var fits = wanted.Select((p, i) =>
            {
                const double floor = FeatureExtractor.RepeatFloor;
                var direct = periods.Where(r => r.Strength >= floor && Math.Abs(r.Ms - p) <= 0.03 * p).ToList();
                // Only the strongest period counts as a multiple: with several weak peaks listed,
                // one or other is nearly always within 3 % of some multiple of any period.
                var related = periods.Take(1).Where(r => r.Strength >= floor && (Multiple(r.Ms, p) || Multiple(p, r.Ms))).ToList();
                return direct.Count > 0 ? Math.Max(0.3, Rise(direct.Max(r => r.Strength), floor, 0.1))
                    : i == 0 && related.Count > 0 ? Math.Max(0.3, 0.6 * Rise(related.Max(r => r.Strength), floor, 0.1))
                    : 0.3;
            }).ToList();

            var seen = periods.Count > 0 ? string.Join(", ", periods.Select(r => $"{r.Ms:0.#} ms ({r.Strength:0.00})")) : "none";
            checks.Add((2.5, new FeatureCheck("Repeating pattern", seen, string.Join(" + ", wanted.Select(p => $"{p:0.##} ms")),
                fits.Average())));
        }

        // Frequency: where the signal was heard, against where this type is known to be.
        var near = known.Where(k => (s.ModeId is not null && k.ModeId == s.ModeId)
            && Math.Abs(k.CentreHz - f.CentreHz) <= Math.Max(250, (k.BandwidthHz / 2) + 150)).ToList();
        var listed = s.FrequenciesKhz?.Any(k => Math.Abs((k * 1e3) - f.CentreHz) <= 500) == true;
        var expects = (s.ModeId is not null && modesWithFrequencies.Contains(s.ModeId)) || s.FrequenciesKhz is { Length: > 0 };
        var frequencyFit = near.Count > 0 && !near.Any(k => NamedRateFits(k.Name, s)) ? 0.8
            : near.Count > 0 || listed ? 1 : expects ? 0.3 : 0.5;
        checks.Add((3, new FeatureCheck("Frequency", $"{f.CentreHz / 1e3:0.0##} kHz",
            near.Count > 0 ? near[0].Name : expects ? "a listed frequency" : "anywhere", frequencyFit)));
        return checks;
    }

    /// <summary>
    /// Whether a listing fits the signature's speed: a listing that names one ("DWD Pinneberg RTTY
    /// 50 Bd") fits only a signature whose main rate is that speed, so FSK 100 Bd, of the same mode,
    /// does not take the credit for a 50 Bd station. A listing that names no speed fits any.
    /// </summary>
    internal static bool NamedRateFits(string name, SignalSignature s)
    {
        var named = System.Text.RegularExpressions.Regex.Match(name, @"(\d+(?:\.\d+)?)\s*Bd\b");
        return !named.Success || s.SymbolRates is not { Length: > 0 } rates
            || !double.TryParse(named.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var bd)
            || Math.Abs(rates[0] - bd) <= (0.03 * bd) + 0.5;
    }

    /// <summary>
    /// Where the normalised cumulant C42/C21² of each kind of modulation lies (noise removed,
    /// measured on HF captures with and without fading): −1 for a constant envelope, −2 for a
    /// carrier or unfiltered BPSK, −0.5 to −0.8 for filtered PSK, about 0 for OFDM and parallel
    /// tones (Gaussian-like sums), and well above 0 for speech and impulses. Null: no expectation.
    /// </summary>
    internal static (double Min, double Max)[]? Cumulant42Ranges(Modulation modulation) => modulation switch
    {
        // Several steady spurs beat like parallel tones: up towards 0.
        Modulation.Carrier => [(-2.1, 0)],
        Modulation.Fsk or Modulation.Mfsk or Modulation.Fm or Modulation.Ook => [(-1.3, -0.6)],
        Modulation.Psk => [(-2.1, -0.4)],
        // Two tones −0.5, many tones towards 0; PACTOR-III's shaped tones sit higher.
        Modulation.ParallelTone => [(-0.6, 1)],
        Modulation.Ofdm => [(-0.35, 0.35)],
        // Speech reads +2 to +4 on the corpus; processed (compressed) speech less.
        Modulation.Analog => [(1, double.PositiveInfinity)],
        // Gaussian noise 0; impulses (buzz, ignition) far above.
        Modulation.Noise => [(-0.35, 0.35), (2, double.PositiveInfinity)],
        // A sweep has a constant envelope; pulses with gaps between them are peaky.
        Modulation.RadarSweep => [(-1.3, -0.6)],
        Modulation.RadarPulse => [(1, double.PositiveInfinity)],
        _ => null,
    };

    private static string Range((double Min, double Max) r) => double.IsPositiveInfinity(r.Max)
        ? $"above {r.Min:0.0#}"
        : $"{r.Min:0.0#} to {r.Max:0.0#}";

    /// <summary>Whether <paramref name="value"/> is 1–8 times <paramref name="period"/>, within 3 %.</summary>
    private static bool Multiple(double value, double period)
    {
        var k = Math.Round(value / period);
        return k is >= 1 and <= 8 && Math.Abs(value - (k * period)) <= 0.03 * period;
    }

    private static string Strongest(IReadOnlyDictionary<Modulation, double> evidence)
    {
        var best = evidence.OrderByDescending(e => e.Value).First();
        return best.Value < 0.05 ? "unclear" : best.Key.ToString();
    }

    /// <summary>1 inside the range (with some slack), falling off by the log ratio outside.</summary>
    private static double BandFit(double value, ValueRange range, double slack = 0.15, double width = 0.25)
    {
        var low = range.Min * (1 - slack);
        var high = range.Max * (1 + slack);
        if (value >= low && value <= high)
        {
            return 1;
        }

        var edge = value < low ? low : high;
        var ratio = Math.Log(Math.Max(value, 1e-6) / Math.Max(edge, 1e-6)) / width;
        return Math.Exp(-(ratio * ratio));
    }

    private static double Gauss(double value, double expected, double tolerance)
    {
        var z = (value - expected) / tolerance;
        return Math.Exp(-0.5 * z * z);
    }

    internal static double Rise(double x, double a, double b) => Math.Clamp((x - a) / (b - a), 0, 1);

    internal static double Fall(double x, double a, double b) => 1 - Rise(x, a, b);

    private static string Hz(double hz) => hz.ToString(hz < 100 ? "0.#" : "0", CultureInfo.InvariantCulture) + " Hz";
}
