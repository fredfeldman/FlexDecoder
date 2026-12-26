using System.Globalization;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Modes.AcarsVhf;
using FlexDecoder.Modes.Paging;
using FlexDecoder.Modes.Dmr;
using FlexDecoder.Modes.DStar;
using FlexDecoder.Modes.Ais;
using FlexDecoder.Modes.Beacon406;
using FlexDecoder.Modes.Radiosonde;
using FlexDecoder.Modes.Aprs;
using FlexDecoder.Modes.Atsc3;
using FlexDecoder.Modes.Pactor;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Stanag;
using FlexDecoder.Modes.Wefax;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Modes.Tones;
using FlexDecoder.Modes.Tones.Cw;
using FlexDecoder.Modes.Vdl2;
using FlexDecoder.Signal.Recording;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Runs a recording through a mode's plug-in as the decoder engine does: the mode's channel
/// extractor per channel, then its channel decoder, timed from the recording's start, flushed at
/// the end.
/// </summary>
internal static class PlugInScan
{
    private const int BlockPairs = 48_000;

    public static int Run(string path, IqRecording meta, double[] channelsKhz, string modeId, bool hex, bool raw)
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"fdscan-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new JsonSettingsService(settingsPath, NullLogger<JsonSettingsService>.Instance);
            var stations = new BuiltInGroundStationDirectory();
            var hfdl = new HfdlDecoderMode(stations, new AircraftTracker(), settings);
            var frequencies = new FrequencyDatabase(stations, settings);
            IDecoderMode[] modes = [hfdl, new AleDecoderMode(settings), new NavtexDecoderMode(settings), new SitorBDecoderMode(settings, frequencies), new DscDecoderMode(settings), new VhfDscDecoderMode(), new SameDecoderMode(), new RttyDecoderMode(), new PactorDecoderMode(), new Pactor3DecoderMode(), new Stanag4285DecoderMode(), new MilStd110ADecoderMode(), new Ale3GDecoderMode(), new AprsDecoderMode(), new AisDecoderMode(), new Beacon406DecoderMode(), new RadiosondeDecoderMode(), new RadiosondeChannelMode(), new Vdl2DecoderMode(), new AcarsVhfDecoderMode(), new PocsagDecoderMode(), new DStarDecoderMode(), new DmrDecoderMode(), new Atsc3DecoderMode(), new WefaxDecoderMode(settings, frequencies, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "wefax-images")), new SelcalMode(), new CwDecoderMode(), new CarrierMode()];
            var mode = modes.FirstOrDefault(m => string.Equals(m.Id, modeId, StringComparison.OrdinalIgnoreCase));
            if (mode is null)
            {
                Console.Error.WriteLine($"Unknown mode '{modeId}'. Modes: {string.Join(", ", modes.Select(m => m.Id))}");
                return 2;
            }

            var messages = new List<(double ChannelKhz, DecodedMessage Message)>();
            var frames = new List<(DateTimeOffset Time, double Khz, string Hex)>();
            if (hex)
            {
                hfdl.BurstDecoded += (_, r) =>
                {
                    if (r.Result.Decoded && r.Result.Frame is { } frame)
                    {
                        lock (frames)
                        {
                            frames.Add((r.Time, r.FrequencyKhz, Convert.ToHexString(frame.Octets)));
                        }
                    }
                };
            }

            var channels = new List<(double Khz, ChannelExtractor Extractor, IChannelDecoder Decoder)>();
            foreach (var khz in channelsKhz)
            {
                try
                {
                    var spec = mode.Channel;
                    var extractor = new ChannelExtractor(meta.SampleRate, meta.CenterFrequencyHz, khz * 1e3,
                        spec.SignalOffsetHz, spec.PassbandHalfWidthHz, spec.TargetRate);
                    var decoder = mode.CreateDecoder(new ChannelContext(khz * 1e3, extractor.OutputRate, Path.GetFileName(path), e =>
                    {
                        if (e is DecodedMessage m)
                        {
                            lock (messages)
                            {
                                messages.Add((khz, m));
                            }
                        }
                    }));
                    channels.Add((khz, extractor, decoder));
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or NotSupportedException)
                {
                    Console.Error.WriteLine($"Skipping {khz} kHz: {ex.Message.Split(Environment.NewLine)[0]}");
                }
            }

            if (channels.Count == 0)
            {
                return 1;
            }

            var bytes = new byte[BlockPairs * 8];
            var samples = new float[BlockPairs * 2];
            long pairsRead = 0;
            using (var file = IqRecording.OpenSamples(path))
            {
                int read;
                while ((read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)) > 0)
                {
                    var pairs = read / 8;
                    Buffer.BlockCopy(bytes, 0, samples, 0, pairs * 8);
                    var time = meta.StartedAt + TimeSpan.FromSeconds(pairsRead / meta.SampleRate);
                    foreach (var ch in channels)
                    {
                        ch.Decoder.Process(ch.Extractor.Process(samples.AsSpan(0, pairs * 2)), time);
                    }

                    pairsRead += pairs;

                    // A file runs far faster than real time: keep the HFDL demodulation queue short
                    // so no burst is dropped.
                    while (hfdl.PendingBursts > 16)
                    {
                        Thread.Sleep(5);
                    }

                    if (read < bytes.Length)
                    {
                        break; // end of a recording that may still be growing
                    }
                }
            }

            foreach (var ch in channels)
            {
                ch.Decoder.Flush();
            }

            while (hfdl.PendingBursts > 0)
            {
                Thread.Sleep(5);
            }

            Console.WriteLine($"{pairsRead / meta.SampleRate:0.0} s of I/Q through the {mode.DisplayName} plug-in");
            foreach (var (khz, extractor, decoder) in channels)
            {
                var mine = messages.Where(m => m.ChannelKhz == khz).Select(m => m.Message).OrderBy(m => m.Time).ToList();
                var stats = decoder.Stats;
                Console.WriteLine();
                Console.WriteLine($"{khz:0.###} kHz ({extractor.OutputRate / 1e3:0.#} kHz out): {mine.Count} messages, found {stats.Found}, decoded {stats.Decoded}");
                foreach (var m in mine)
                {
                    var snr = m.SnrDb is { } s ? s.ToString("0", CultureInfo.InvariantCulture) + " dB" : "";
                    Console.WriteLine($"  {m.Time:HH:mm:ss.fff}  {snr,6}  {(Math.Abs((m.FrequencyHz / 1e3) - khz) < 1e-6 ? "" : $"{m.FrequencyHz / 1e3:0.00} kHz  ")}{m.Summary}");
                    if (raw && m.Raw is { Length: > 0 } text)
                    {
                        foreach (var line in text.Split('\n'))
                        {
                            Console.WriteLine($"      {line.TrimEnd()}");
                        }
                    }
                }

                foreach (var f in frames.Where(f => Math.Abs(f.Khz - khz) < 1e-6).OrderBy(f => f.Time))
                {
                    Console.WriteLine($"  frame {f.Time:HH:mm:ss.fff}  {f.Hex}");
                }

                decoder.Dispose();
            }

            if (hfdl.DroppedBursts > 0)
            {
                Console.WriteLine($"{hfdl.DroppedBursts} bursts dropped");
            }

            return 0;
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }
}
