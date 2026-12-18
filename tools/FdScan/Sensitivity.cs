using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Hfdl;

/// <summary>
/// fdscan sensitivity: decode rate against SNR on synthetic bursts through simulated HF channels.
/// </summary>
internal static class Sensitivity
{
    public const string Usage = """
               fdscan sensitivity [--channel awgn,good,moderate,poor,flutter] [--modes 300,600,1200,1800]
                                    [--interleaver short|long|both] [--snr <from>:<to>:<step>] [--trials N]
                                    [--seed N] [--clock-ppm N] [--no-clock-track] [--csv <file>]

        sensitivity: encodes random 64-octet frames, passes them through a simulated HF channel
        (AWGN or ITU-R F.1487 Watterson fading) at each SNR (dB in 3 kHz), and reports how many the
        decoder alone, the energy and prekey burst detectors, and each detector + decoder get right.
        Defaults: all channels but flutter, all four rates, short interleaver, SNR -6:20:2, 40 trials.
        --clock-ppm runs the transmitter's clock that much fast against the receiver's (symbol timing drift);
        --no-clock-track decodes without following it, to measure what tracking adds.
        """;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static int Run(string[] args)
    {
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;

        var channels = (Option("--channel") ?? "awgn,good,moderate,poor").Split(',').Select(HfChannelProfile.Parse).ToList();
        var rates = (Option("--modes") ?? "300,600,1200,1800").Split(',').Select(s => int.Parse(s, Inv)).ToList();
        var interleaver = Option("--interleaver") ?? "short";
        var longs = interleaver switch { "short" => new[] { false }, "long" => [true], "both" => [false, true], _ => throw new ArgumentException("--interleaver short|long|both") };
        var snr = (Option("--snr") ?? "-6:20:2").Split(':').Select(s => double.Parse(s, Inv)).ToArray();
        var trials = int.Parse(Option("--trials") ?? "40", Inv);
        var seed = int.Parse(Option("--seed") ?? "1", Inv);
        var csv = Option("--csv");
        var clockPpm = double.Parse(Option("--clock-ppm") ?? "0", Inv);
        var decoder = new HfdlBurstDecoder { TrackClock = !args.Contains("--no-clock-track") };

        var snrs = new List<double>();
        for (var s = snr[0]; s <= snr[1] + 1e-9; s += snr[2])
        {
            snrs.Add(Math.Round(s, 2));
        }

        var jobs = (from c in channels
                    from l in longs
                    from r in rates
                    from s in snrs
                    select (Channel: c, Mode: new HfdlMode(r, l), Snr: s)).ToList();
        Console.WriteLine($"{jobs.Count} points × {trials} trials on {Environment.ProcessorCount} threads…");
        var clock = Stopwatch.StartNew();
        var results = new ConcurrentBag<HfdlSensitivityPoint>();
        var done = 0;
        Parallel.ForEach(jobs, job =>
        {
            results.Add(HfdlSensitivity.Measure(job.Mode, job.Channel, job.Snr, trials, seed, decoder, clockPpm: clockPpm));
            var n = Interlocked.Increment(ref done);
            if (n % Math.Max(1, jobs.Count / 20) == 0)
            {
                Console.Error.Write($"\r{n}/{jobs.Count}  ");
            }
        });
        Console.Error.WriteLine();
        Console.WriteLine($"{clock.Elapsed.TotalSeconds:0} s");

        foreach (var group in results.GroupBy(p => (p.Channel, p.Mode)).OrderBy(g => channels.FindIndex(c => c.Name == g.Key.Channel)).ThenBy(g => g.Key.Mode.LongInterleaver).ThenBy(g => g.Key.Mode.BitRate))
        {
            Console.WriteLine();
            Console.WriteLine($"{group.Key.Channel}, {group.Key.Mode}  (decoded = decoder given the burst; energy/prekey = detector found it, then detector + decoder; known-sync = sync, carrier and mode given)");
            Console.WriteLine("  SNR/3k  Eb/N0   synced  decoded   energy  +decode   prekey  +sync  +decode   known-sync   false-CRC");
            foreach (var p in group.OrderBy(p => p.SnrDb))
            {
                Console.WriteLine(string.Create(Inv,
                    $"  {p.SnrDb,6:0.0}  {p.EbN0Db,5:0.0}   {Pct(p.SyncedRate),6}  {Pct(p.DecodedRate),7}   {Pct(p.DetectedRate),6}  {Pct(p.EndToEndRate),7}   {Pct(p.PrekeyFoundRate),6}  {Pct(p.PrekeySyncedRate),5}  {Pct(p.PrekeyEndToEndRate),7}   {Pct(p.KnownSyncDecodedRate),10}   {p.FalseCrc,5}"));
            }

            var threshold = Threshold(group, p => p.DecodedRate);
            var energyThreshold = Threshold(group, p => p.EndToEndRate);
            var prekeyThreshold = Threshold(group, p => p.PrekeyEndToEndRate);
            var knownThreshold = Threshold(group, p => p.KnownSyncDecodedRate);
            Console.WriteLine(string.Create(Inv,
                $"  90 % decoded from {Db(threshold)} dB SNR (decoder alone), {Db(energyThreshold)} dB (energy detector), {Db(prekeyThreshold)} dB (prekey detector), {Db(knownThreshold)} dB (known sync)"));
        }

        if (csv is not null)
        {
            var sb = new StringBuilder("channel,bitrate,long_interleaver,snr_db_3khz,ebn0_db,trials,detected,synced,decoded,end_to_end,prekey_found,prekey_end_to_end,prekey_synced,known_sync_decoded,false_crc\n");
            foreach (var p in results.OrderBy(p => p.Channel).ThenBy(p => p.Mode.LongInterleaver).ThenBy(p => p.Mode.BitRate).ThenBy(p => p.SnrDb))
            {
                sb.AppendLine(string.Create(Inv,
                    $"{p.Channel},{p.Mode.BitRate},{p.Mode.LongInterleaver},{p.SnrDb},{p.EbN0Db:0.00},{p.Trials},{p.Detected},{p.Synced},{p.Decoded},{p.EndToEnd},{p.PrekeyFound},{p.PrekeyEndToEnd},{p.PrekeySynced},{p.KnownSyncDecoded},{p.FalseCrc}"));
            }

            File.WriteAllText(csv, sb.ToString());
            Console.WriteLine($"Wrote {csv}");
        }

        return 0;
    }

    private static string Pct(double rate) => $"{rate * 100:0}%";

    private static string Db(double? v) => v is { } d ? d.ToString("0.0", Inv) : "—";

    /// <summary>Lowest SNR from which every higher point reaches 90 %, interpolated between points.</summary>
    private static double? Threshold(IEnumerable<HfdlSensitivityPoint> points, Func<HfdlSensitivityPoint, double> rate)
    {
        var sorted = points.OrderBy(p => p.SnrDb).ToList();
        var i = sorted.Count - 1;
        if (i < 0 || rate(sorted[i]) < 0.9)
        {
            return null;
        }

        while (i > 0 && rate(sorted[i - 1]) >= 0.9)
        {
            i--;
        }

        if (i == 0)
        {
            return sorted[0].SnrDb;
        }

        var (lo, hi) = (sorted[i - 1], sorted[i]);
        var f = (0.9 - rate(lo)) / Math.Max(1e-9, rate(hi) - rate(lo));
        return lo.SnrDb + (f * (hi.SnrDb - lo.SnrDb));
    }
}
