using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>Results of many trial bursts at one mode, channel and SNR.</summary>
/// <param name="SnrDb">Signal over noise in 3 kHz (mean signal power, before fading).</param>
/// <param name="Detected">Bursts the energy detector found.</param>
/// <param name="Synced">Bursts whose preamble the decoder found, given the true burst window.</param>
/// <param name="Decoded">Bursts decoded correctly given the true burst window: the decoder alone.</param>
/// <param name="EndToEnd">Bursts decoded correctly from what the energy detector cut out.</param>
/// <param name="PrekeyFound">Bursts the prekey detector (<see cref="HfdlPreambleDetector"/>) found.</param>
/// <param name="PrekeyEndToEnd">Bursts decoded correctly from what the prekey detector cut out, with its hint: what the app achieves.</param>
/// <param name="PrekeySynced">Bursts where the decoder, given the prekey detector's window, found the right sync position.</param>
/// <param name="KnownSyncDecoded">Bursts decoded with sync, carrier and mode given: the bound that better sync could reach.</param>
/// <param name="FalseCrc">Frames that passed the CRC with wrong content (should stay 0).</param>
public sealed record HfdlSensitivityPoint(
    HfdlMode Mode,
    string Channel,
    double SnrDb,
    int Trials,
    int Detected,
    int Synced,
    int Decoded,
    int EndToEnd,
    int PrekeyFound,
    int PrekeyEndToEnd,
    int PrekeySynced,
    int KnownSyncDecoded,
    int FalseCrc)
{
    /// <summary>Eb/N0 for the mode's user bit rate: SNR in 3 kHz + 10·log10(3000 / bit rate).</summary>
    public double EbN0Db => SnrDb + (10 * Math.Log10(3000.0 / Mode.BitRate));

    public double DetectedRate => (double)Detected / Trials;

    public double SyncedRate => (double)Synced / Trials;

    public double DecodedRate => (double)Decoded / Trials;

    public double EndToEndRate => (double)EndToEnd / Trials;

    public double PrekeyFoundRate => (double)PrekeyFound / Trials;

    public double PrekeyEndToEndRate => (double)PrekeyEndToEnd / Trials;

    public double PrekeySyncedRate => (double)PrekeySynced / Trials;

    public double KnownSyncDecodedRate => (double)KnownSyncDecoded / Trials;
}

/// <summary>
/// Measures the HFDL receive chain on synthetic bursts: each trial encodes a random 64-octet
/// frame (<see cref="HfdlBurstEncoder"/>), passes it through an <see cref="HfChannelProfile"/>
/// with a random carrier offset and timing, adds noise, filters it with the real channel
/// extractor, then runs the burst detector and decoder as the app does.
/// </summary>
public static class HfdlSensitivity
{
    private const double Rate = ChannelExtractor.TargetOutputRate;

    /// <summary>Noise before the burst, so the detector has learnt the noise floor.</summary>
    public static TimeSpan LeadIn { get; } = TimeSpan.FromSeconds(2);

    /// <summary>Largest carrier error tried, ±Hz (radio and station error; on air about 23 Hz).</summary>
    public const double MaxOffsetHz = 40;

    /// <summary>Runs <paramref name="trials"/> bursts. The same seed gives the same result.</summary>
    public static HfdlSensitivityPoint Measure(HfdlMode mode, HfChannelProfile channel, double snrDb, int trials, int seed,
        HfdlBurstDecoder? decoder = null, BurstDetectorOptions? detectorOptions = null, double clockPpm = 0)
    {
        decoder ??= new HfdlBurstDecoder();
        int detected = 0, synced = 0, decoded = 0, endToEnd = 0, prekeyFound = 0, prekeyEndToEnd = 0, prekeySynced = 0, knownSync = 0, falseCrc = 0;
        for (var t = 0; t < trials; t++)
        {
            var random = new Random(TrialSeed(seed, t, mode, channel, snrDb));
            var trial = Trial(mode, channel, snrDb, random, decoder, detectorOptions, clockPpm);
            detected += trial.Detected ? 1 : 0;
            synced += trial.Synced ? 1 : 0;
            decoded += trial.Decoded ? 1 : 0;
            endToEnd += trial.EndToEnd ? 1 : 0;
            prekeyFound += trial.PrekeyFound ? 1 : 0;
            prekeyEndToEnd += trial.PrekeyEndToEnd ? 1 : 0;
            prekeySynced += trial.PrekeySynced ? 1 : 0;
            knownSync += trial.KnownSync ? 1 : 0;
            falseCrc += trial.FalseCrc;
        }

        return new HfdlSensitivityPoint(mode, channel.Name, snrDb, trials, detected, synced, decoded, endToEnd, prekeyFound, prekeyEndToEnd, prekeySynced, knownSync, falseCrc);
    }

    /// <summary>A seed that is the same in every run (HashCode.Combine is not: it changes per process).</summary>
    private static int TrialSeed(int seed, int trial, HfdlMode mode, HfChannelProfile channel, double snrDb)
    {
        unchecked
        {
            var h = 17L;
            foreach (var v in new long[] { seed, trial, mode.BitRate, mode.LongInterleaver ? 1 : 0, (long)Math.Round(snrDb * 100) })
            {
                h = (h * 1_000_003) ^ v;
            }

            foreach (var c in channel.Name)
            {
                h = (h * 31) + c;
            }

            return (int)(h ^ (h >> 32));
        }
    }

    private static (bool Detected, bool Synced, bool Decoded, bool EndToEnd, bool PrekeyFound, bool PrekeyEndToEnd, bool PrekeySynced, bool KnownSync, int FalseCrc) Trial(
        HfdlMode mode, HfChannelProfile channel, double snrDb, Random random, HfdlBurstDecoder decoder,
        BurstDetectorOptions? detectorOptions, double clockPpm)
    {
        var octets = HfdlBurstEncoder.TestFrame(mode, random);
        var clean = HfdlBurstEncoder.Modulate(octets, mode);
        if (clockPpm != 0)
        {
            clean = HfChannelSimulator.ClockOffset(clean, clockPpm);
        }

        var power = HfChannelSimulator.MeanPower(clean);

        // Random timing (fraction of a symbol and more) and carrier offset.
        var lead = (int)(LeadIn.TotalSeconds * Rate) + random.Next(0, 60);
        var tail = (int)(0.5 * Rate);
        var offset = ((2 * random.NextDouble()) - 1) * MaxOffsetHz;
        var air = HfChannelSimulator.Apply(clean, Rate, channel, power, snrDb, offset, lead, tail, random);

        // The real channel filter, as the receiver applies it (no shift: the signal is already at 0 Hz).
        var extractor = new ChannelExtractor(Rate, ChannelExtractor.HfdlCarrierOffsetHz, 0);
        var iq = extractor.Process(air);

        var falseCrc = 0;
        bool Correct(HfdlBurstResult r)
        {
            if (!r.Decoded)
            {
                return false;
            }

            if (r.Frame!.Octets.AsSpan(0, HfdlFrame.SpduLength + 2).SequenceEqual(octets.AsSpan(0, HfdlFrame.SpduLength + 2)))
            {
                return true;
            }

            falseCrc++;
            return false;
        }

        // The decoder alone: the true burst with 40 ms before and 100 ms after.
        var burstPairs = clean.Length / 2;
        var from = lead - (int)(0.04 * Rate);
        var to = Math.Min(iq.Length / 2, lead + burstPairs + (int)(0.1 * Rate));
        var window = decoder.Decode(iq.AsSpan(2 * from, 2 * (to - from)), Rate);
        var decoded = Correct(window);

        // Detector then decoder, as in the app.
        var detector = new BurstDetector(Rate, detectorOptions);
        var bursts = detector.Process(iq).ToList();
        if (detector.Flush() is { } last)
        {
            bursts.Add(last);
        }

        var startSeconds = lead / Rate;
        var found = bursts.Where(b => Math.Abs(b.Start.TotalSeconds - startSeconds) < 0.5 || (b.Start.TotalSeconds < startSeconds && b.Start.TotalSeconds + b.Duration.TotalSeconds > startSeconds)).ToList();
        var endToEnd = found.Any(b => Correct(decoder.Decode(b.Samples, b.SampleRate)));

        // Prekey detector then decoder with its hint, as in the app.
        var prekeyDetector = new HfdlPreambleDetector(Rate);
        var windows = prekeyDetector.Process(iq).Concat(prekeyDetector.Flush()).ToList();
        var prekeys = windows.Where(w => Math.Abs((w.Burst.Start + w.PrekeyAt).TotalSeconds - startSeconds) < 0.25).ToList();
        var prekeyEndToEnd = false;
        var prekeySynced = false;
        // Where the first A sequence appears in the decoder: after the prekey, delayed 11.25 ms by the channel and receive filters (measured).
        var firstA = TimeSpan.FromSeconds((HfdlPhy.PrekeySymbols / HfdlPhy.SymbolRate) + 0.01125);
        foreach (var w in prekeys)
        {
            var r = decoder.Decode(w);
            prekeyEndToEnd |= Correct(r);
            var known = decoder.DecodeWithKnownSync(w.Burst.Samples, Rate, offset, TimeSpan.FromSeconds((lead - w.Burst.StartSample) / Rate) + firstA, mode);
            prekeySynced |= r.SyncAt is { } at && known.SyncAt is { } truth && Math.Abs((at - truth).TotalSeconds) <= 3 / 7200.0;
        }

        // Sync, carrier and mode given, on the true window.
        var knownSync = Correct(decoder.DecodeWithKnownSync(iq.AsSpan(2 * from, 2 * (to - from)), Rate, offset,
            TimeSpan.FromSeconds((lead - from) / Rate) + firstA, mode));

        return (found.Count > 0, window.Synced, decoded, endToEnd, prekeys.Count > 0, prekeyEndToEnd, prekeySynced, knownSync, falseCrc);
    }
}
