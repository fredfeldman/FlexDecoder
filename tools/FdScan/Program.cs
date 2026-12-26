using System.Globalization;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Signal.Recording;

// fdscan: runs the channel extractor, prekey detector and HFDL burst decoder over an I/Q
// recording made by FlexDecoder or HFDL Client, and lists the bursts on each HFDL channel with what they held. With --dump, writes each burst
// as a small 12 kHz .cf32 (+ .json) recording, useful as test data for the demodulator.
// With --ale, the channels are 2G ALE dial frequencies instead, and decoded calls are listed.

if (args.Length >= 1 && args[0] == "sensitivity")
{
    return Sensitivity.Run(args);
}

if (args.Length < 2 || args.Contains("-h") || args.Contains("--help"))
{
    Console.WriteLine("""
        usage: fdscan <recording.cf32> <channel kHz>[,<channel kHz>...] [--dump <folder>] [--hex] [--energy]
               fdscan <recording.cf32> <channel kHz>[,...] --ale
               fdscan <recording.cf32> <channel kHz>[,...] --mode <hfdl|ale|navtex|sitorb|dsc|dsc-vhf|same|rtty|pactor|pactor3|selcal|wefax|stanag4285|milstd110a|stanag4538|aprs|ais|vdl2|acars-vhf|pocsag|dstar|dmr|atsc3|cw|beacon406|rs41|rs41-channel|carrier> [--hex] [--raw]
        """ + Sensitivity.Usage + """

        Channels are HFDL frequencies as published (USB dial), e.g. 13276,13303.
        Bursts are found by their prekey tone, as the app does; --energy uses the older power detector.
        With --ale they are 2G ALE dial frequencies, e.g. 14109, and ALE calls are decoded.
        With --mode the recording goes through the app's plug-in for that mode, exactly as the
        decoder engine runs it, and its messages are listed (--raw adds each message's raw text,
        --hex each HFDL frame in hex).
        For --mode aprs give the FM carrier, e.g. 144390 (the recording must cover ±8 kHz around it).
        For --mode vdl2 give the channel centre, e.g. 136975 (the recording must cover ±9 kHz around it).
        For --mode ais give the channel centres, e.g. 161975,162025 (each needs ±10 kHz); --raw prints the NMEA !AIVDM sentences.
        For --mode beacon406 give 406031,406063; every beacon within 16 kHz of each is read (±17.5 kHz must be covered).
        For --mode rs41 give any frequency from 400 to 406 MHz, e.g. 403500; every RS41 radiosonde within 100 kHz is read
            (±106 kHz must be covered). For --mode rs41-channel give the sonde's own frequency (±11 kHz must be covered).
        For --mode cw give any carrier frequency, e.g. 7030; every signal within 2 kHz of it is read.
        For --mode atsc3 give the TV channel centre, e.g. 557000 for UHF channel 27 (the recording must
        cover ±3 MHz around it, so 6.912 MS/s or more); each bootstrap is read, an unchanged one listed
        once a minute.
        The recording needs its .json sidecar for sample rate and centre frequency.
        """);
    return args.Length < 2 ? 2 : 0;
}

var path = args[0];
var channelsKhz = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
var dumpIndex = Array.IndexOf(args, "--dump");
var dumpFolder = dumpIndex >= 0 && dumpIndex + 1 < args.Length ? args[dumpIndex + 1] : null;

var meta = IqRecording.Load(path);
if (IqSampleFormat.Normalise(meta.SampleFormat) != IqSampleFormat.Cf32)
{
    Console.Error.WriteLine($"fdscan reads cf32 recordings only; this one is {meta.SampleFormat}.");
    return 1;
}

path = IqRecording.SamplesPath(path);
Console.WriteLine($"{Path.GetFileName(path)}: {meta.SampleRate / 1e3:0.#} kHz wide, centre {meta.CenterFrequencyHz / 1e6:0.000000} MHz, started {meta.StartedAt:u}");

if (args.Contains("--ale"))
{
    return ScanAle(path, meta, channelsKhz);
}

var modeIndex = Array.IndexOf(args, "--mode");
if (modeIndex >= 0)
{
    return modeIndex + 1 < args.Length
        ? PlugInScan.Run(path, meta, channelsKhz, args[modeIndex + 1], args.Contains("--hex"), args.Contains("--raw"))
        : 2;
}

var useEnergy = args.Contains("--energy");
var channels = new List<(double Khz, ChannelExtractor Extractor, BurstDetector Energy, HfdlPreambleDetector Prekey, List<(Burst Burst, HfdlDecodeHint? Hint)> Bursts)>();
foreach (var khz in channelsKhz)
{
    try
    {
        var extractor = new ChannelExtractor(meta.SampleRate, meta.CenterFrequencyHz, khz * 1e3);
        channels.Add((khz, extractor, new BurstDetector(extractor.OutputRate), new HfdlPreambleDetector(extractor.OutputRate), []));
    }
    catch (ArgumentOutOfRangeException ex)
    {
        Console.Error.WriteLine($"Skipping {khz} kHz: {ex.Message.Split(Environment.NewLine)[0]}");
    }
}

if (channels.Count == 0)
{
    return 1;
}

const int blockPairs = 48_000;
var bytes = new byte[blockPairs * 8];
var samples = new float[blockPairs * 2];
long totalPairs = 0;
using (var file = IqRecording.OpenSamples(path))
{
    int read;
    while ((read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)) > 0)
    {
        var pairs = read / 8;
        Buffer.BlockCopy(bytes, 0, samples, 0, pairs * 8); // .cf32 is little-endian, as is x86/x64/ARM64
        var block = samples.AsSpan(0, pairs * 2);
        foreach (var ch in channels)
        {
            var narrow = ch.Extractor.Process(block);
            if (useEnergy)
            {
                ch.Bursts.AddRange(ch.Energy.Process(narrow).Select(b => (b, (HfdlDecodeHint?)null)));
            }
            else
            {
                ch.Bursts.AddRange(ch.Prekey.Process(narrow).Select(b => (b.Burst, (HfdlDecodeHint?)b.Hint)));
            }
        }

        totalPairs += pairs;

        // A short read is the end of the file as it was: a recording still being written may
        // grow again, and reading on would start part-way through a sample.
        if (read < bytes.Length)
        {
            break;
        }
    }
}

foreach (var ch in channels)
{
    if (useEnergy && ch.Energy.Flush() is { } last)
    {
        ch.Bursts.Add((last, null));
    }
    else if (!useEnergy)
    {
        ch.Bursts.AddRange(ch.Prekey.Flush().Select(b => (b.Burst, (HfdlDecodeHint?)b.Hint)));
    }
}

Console.WriteLine($"{totalPairs / meta.SampleRate:0.0} s of I/Q");
foreach (var (khz, extractor, energy, _, bursts) in channels)
{
    Console.WriteLine();
    Console.WriteLine(useEnergy
        ? $"{khz:0.###} kHz (offset {extractor.OffsetHz:+0;-0} Hz, {extractor.OutputRate / 1e3:0.#} kHz out, noise {energy.NoiseDbfs:0.0} dBFS): {bursts.Count} bursts"
        : $"{khz:0.###} kHz (offset {extractor.OffsetHz:+0;-0} Hz, {extractor.OutputRate / 1e3:0.#} kHz out): {bursts.Count} prekeys");
    if (bursts.Count > 0)
    {
        Console.WriteLine(useEnergy
            ? "    start s   UTC        active s   peak SNR   mean SNR   decode"
            : "    start s   UTC        carrier    score      decode");
    }

    var stations = new FlexDecoder.Core.GroundStations.BuiltInGroundStationDirectory();
    var decoder = new HfdlBurstDecoder { IsKnownGroundStation = id => stations.Find(id) is not null };
    var reassembler = new AcarsReassembler();
    var formatter = new HfdlPduFormatter(
        id => stations.Find(id)?.Name,
        (id, i) => stations.Find(id)?.FrequenciesKhz is { } f && i < f.Count ? f[i] : null);
    for (var i = 0; i < bursts.Count; i++)
    {
        var (b, hint) = bursts[i];
        var start = b.Start + (hint?.PrekeyAt ?? TimeSpan.Zero);
        var utc = meta.StartedAt + start;
        var r = decoder.Decode(b.Samples, b.SampleRate, hint);
        var decoded = r.Decoded
            ? $"{r.Frame}, {r.Mode}, {r.FrequencyOffsetHz:+0.0;-0.0} Hz, clock {r.ClockPpm:+0;-0} ppm, probe SNR {r.SnrDb:0} dB: {Convert.ToHexString(r.Frame!.Octets, 0, Math.Min(12, r.Frame.Octets.Length))}…"
            : r.Synced ? $"synced ({r.Mode}), {r.Failure}" : r.Failure;
        Console.WriteLine(hint is null
            ? $"  {start.TotalSeconds,9:0.000}   {utc:HH:mm:ss}   {b.ActiveDuration.TotalSeconds,8:0.00}   {b.PeakSnrDb,6:0.0} dB  {b.MeanSnrDb,6:0.0} dB   {decoded}"
            : $"  {start.TotalSeconds,9:0.000}   {utc:HH:mm:ss}   {hint.FrequencyOffsetHz,+6:+0.0;-0.0} Hz  {b.PeakSnrDb,5:0.0} dB   {decoded}");
        if (r.Decoded && args.Contains("--hex"))
        {
            Console.WriteLine($"      {Convert.ToHexString(r.Frame!.Octets)}");
        }

        if (r.Decoded && HfdlPduParser.Parse(r.Frame!) is { } parsed)
        {
            var pdu = reassembler.Apply(parsed, utc);
            foreach (var line in formatter.Details(pdu).Split('\n'))
            {
                Console.WriteLine($"      {line.TrimEnd()}");
            }
        }

        if (dumpFolder is not null)
        {
            Directory.CreateDirectory(dumpFolder);
            var name = Path.Combine(dumpFolder, $"{Path.GetFileNameWithoutExtension(path)}-{khz:0}kHz-burst{i + 1:00}.cf32");
            var raw = new byte[b.Samples.Length * 4];
            Buffer.BlockCopy(b.Samples, 0, raw, 0, raw.Length);
            File.WriteAllBytes(name, raw);
            new IqRecording(b.SampleRate, (khz * 1e3) + ChannelExtractor.HfdlCarrierOffsetHz, utc,
                $"fdscan burst from {Path.GetFileName(path)}").Save(name);
        }
    }
}

return 0;

static void ReadBlocks(string path, Action<ReadOnlyMemory<float>> onBlock)
{
    const int blockPairs = 48_000;
    var bytes = new byte[blockPairs * 8];
    var samples = new float[blockPairs * 2];
    using var file = IqRecording.OpenSamples(path);
    int read;
    while ((read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)) > 0)
    {
        var pairs = read / 8;
        Buffer.BlockCopy(bytes, 0, samples, 0, pairs * 8);
        onBlock(samples.AsMemory(0, pairs * 2));
        if (read < bytes.Length)
        {
            break; // end of a recording that may still be growing
        }
    }
}

static int ScanAle(string path, IqRecording meta, double[] channelsKhz)
{
    var receivers = new List<(double Khz, AleChannelReceiver Receiver, List<AleWord> Words, List<AleCall> Calls)>();
    foreach (var khz in channelsKhz)
    {
        try
        {
            receivers.Add((khz, new AleChannelReceiver(meta.SampleRate, meta.CenterFrequencyHz, khz * 1e3), [], []));
        }
        catch (NotSupportedException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Console.Error.WriteLine($"Skipping {khz} kHz: {ex.Message.Split(Environment.NewLine)[0]}");
        }
    }

    if (receivers.Count == 0)
    {
        return 1;
    }

    long pairsRead = 0;
    ReadBlocks(path, block =>
    {
        foreach (var r in receivers)
        {
            var (words, calls) = r.Receiver.Process(block.Span);
            r.Words.AddRange(words);
            r.Calls.AddRange(calls);
        }

        pairsRead += block.Length / 2;
    });

    Console.WriteLine($"{pairsRead / meta.SampleRate:0.0} s of I/Q");
    foreach (var (khz, receiver, words, calls) in receivers)
    {
        var (lastWords, lastCalls) = receiver.Flush();
        words.AddRange(lastWords);
        calls.AddRange(lastCalls);

        Console.WriteLine();
        Console.WriteLine($"ALE {khz:0.###} kHz: {words.Count} words, {calls.Count} transmissions");
        foreach (var w in words)
        {
            Console.WriteLine($"  {w.StartSample / receiver.OutputRate,9:0.000} s  {w,-10}  votes {w.Unanimous}/48, Golay fixed {w.Corrected}");
        }

        foreach (var c in calls)
        {
            var utc = meta.StartedAt + c.Start;
            Console.WriteLine($"  {utc:HH:mm:ss}  {c.Kind,-9} {c.Text}   ({c.Words.Count} words, {c.Duration.TotalSeconds:0.0} s)");
        }
    }

    return 0;
}
