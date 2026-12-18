using System.Globalization;
using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// One preamble attempt after a bootstrap: null <see cref="Decode"/> when L1-Basic could not be
/// read. <see cref="StartSeconds"/> is where the preamble starts, counted from the first sample pushed.
/// </summary>
public sealed record PreambleReception(BootstrapDetection Bootstrap, PreambleDecode? Decode, double StartSeconds = 0);

/// <summary>What a frame gave: the PLP cells of its subframes as they finish, and whether it is over (or lost).</summary>
public sealed record FrameProgress(PreambleReception Preamble, FrameDecoder Decoder, List<SubframePlpCells> Cells, bool Finished, bool Lost);

/// <summary>
/// Keeps the last part of the channel's samples and, after each ATSC 3.0 bootstrap, cuts out the
/// preamble that follows it, removes the carrier offset the bootstrap measured, brings it to the
/// post-bootstrap sample rate and reads the L1 signalling (A/322 §7.2.5).
/// </summary>
public sealed class PreambleReceiver
{
    private const int MarginSamples = 64;
    private readonly double _rate;
    private readonly int _capacity;
    private readonly List<(BootstrapDetection Detection, double Start)> _pending = [];
    private readonly List<FrameJob> _frames = [];

    /// <summary>A frame being demodulated as its samples come in: mixed down and resampled by its own chain.</summary>
    private sealed class FrameJob
    {
        public required PreambleReception Preamble;
        public required FrameDecoder Decoder;
        public required double OffsetHz;
        public RationalResampler? Resampler;
        public long Cursor;        // next channel sample to take
        public long Skip;          // output samples before the preamble start still to drop
    }
    private float[] _buffer;
    private long _base;   // index of the first sample held
    private long _end;    // index after the last sample held

    /// <param name="sampleRate">Rate of the samples given to <see cref="Push"/>.</param>
    /// <param name="historySeconds">How far back a bootstrap may start, seconds.</param>
    public PreambleReceiver(double sampleRate, double historySeconds = 0.2)
    {
        _rate = sampleRate;
        _capacity = (int)(sampleRate * historySeconds);
        _buffer = new float[2 * _capacity];
    }

    /// <summary>Preambles not decoded because they used something not supported, or failed.</summary>
    public long Failed { get; private set; }

    /// <summary>Adds samples (interleaved I/Q at the channel rate).</summary>
    public void Push(ReadOnlySpan<float> iq)
    {
        int n = iq.Length / 2;
        if (n >= _capacity)
        {
            iq[^(2 * _capacity)..].CopyTo(_buffer);
            _end += n;
            _base = _end - _capacity;
            return;
        }

        int held = (int)(_end - _base);
        if (held + n > _capacity)
        {
            int drop = held + n - _capacity;
            Array.Copy(_buffer, 2 * drop, _buffer, 0, 2 * (held - drop));
            _base += drop;
            held -= drop;
        }
        iq.CopyTo(_buffer.AsSpan(2 * held));
        _end += n;
    }

    /// <summary>Queues the preamble after a bootstrap that started <paramref name="bootstrapStartSeconds"/> after the first sample pushed.</summary>
    public void Expect(BootstrapDetection detection, double bootstrapStartSeconds)
    {
        if (detection.Info.Preamble is not null && detection.Info.PostBootstrapSampleRateHz is not null)
            _pending.Add((detection, bootstrapStartSeconds + (detection.Info.SymbolCount * Bootstrap.SymbolLength / Bootstrap.SampleRate)));
    }

    /// <summary>Decodes every queued preamble whose samples have all arrived.</summary>
    public IReadOnlyList<PreambleReception> Poll()
    {
        var done = new List<PreambleReception>();
        for (int i = 0; i < _pending.Count; i++)
        {
            var (detection, start) = _pending[i];
            var p = detection.Info.Preamble!;
            double outRate = detection.Info.PostBootstrapSampleRateHz!.Value;
            double seconds = (PreambleDemodulator.Length(p, 8) + (2 * MarginSamples)) / outRate;
            long first = (long)Math.Floor((start * _rate) - (MarginSamples * _rate / outRate)) - 64;
            long last = (long)Math.Ceiling((start + seconds) * _rate) + 64;
            if (first < _base)
            {
                _pending.RemoveAt(i--);
                Failed++;
                done.Add(new(detection, null, start));
                continue;
            }
            if (last > _end)
                continue;

            _pending.RemoveAt(i--);
            var samples = Extract(first, last, start, detection.FrequencyOffsetHz, outRate, out int preambleStart);
            var decode = preambleStart >= 0 ? PreambleDemodulator.Decode(samples.AsSpan(preambleStart), p) : null;
            if (decode is null || decode.DetailProblem is not null)
                Failed++;
            done.Add(new(detection, decode, start));
        }
        return done;
    }

    public void Reset()
    {
        _pending.Clear();
        _frames.Clear();
        _base = _end = 0;
    }

    /// <summary>
    /// Demodulates the subframes after a decoded preamble as their samples arrive, through
    /// <paramref name="decoder"/>. Call right after <see cref="Poll"/> returned the preamble.
    /// </summary>
    public void StartFrame(PreambleReception preamble, FrameDecoder decoder)
    {
        double outRate = preamble.Bootstrap.Info.PostBootstrapSampleRateHz!.Value;
        long first = Math.Max(_base, (long)Math.Floor((preamble.StartSeconds * _rate) - (MarginSamples * _rate / outRate)) - 64);
        var job = new FrameJob { Preamble = preamble, Decoder = decoder, OffsetHz = preamble.Bootstrap.FrequencyOffsetHz, Cursor = first };
        double delay = 0;
        if (Math.Abs(outRate - _rate) >= 1)
        {
            var (up, down) = Atsc3ChannelDecoder.Ratio(outRate / _rate);
            double nyquist = Math.Min(_rate, outRate) / 2;
            job.Resampler = new RationalResampler(up, down, _rate, Math.Min(outRate * 0.4220, 0.97 * nyquist));
            delay = job.Resampler.GroupDelayOutputSamples;
        }
        job.Skip = Math.Max(0, (long)Math.Round(((preamble.StartSeconds - (first / _rate)) * outRate) + delay));
        _frames.Add(job);
    }

    /// <summary>Frames in progress.</summary>
    public int FramesInProgress => _frames.Count;

    /// <summary>Feeds the frames in progress with the samples that have arrived; reports each one's new subframes.</summary>
    public List<FrameProgress> PollFrames()
    {
        var output = new List<FrameProgress>();
        for (int i = 0; i < _frames.Count; i++)
        {
            var job = _frames[i];
            if (job.Cursor < _base)
            {
                _frames.RemoveAt(i--);
                output.Add(new(job.Preamble, job.Decoder, [], true, true));
                continue;
            }
            while (job.Cursor < _end && !job.Decoder.Done)
            {
                int n = (int)Math.Min(_end - job.Cursor, 65536);
                var mixed = new float[2 * n];
                double step = -2 * Math.PI * job.OffsetHz / _rate;
                for (int t = 0; t < n; t++)
                {
                    long index = job.Cursor + t;
                    int j = 2 * (int)(index - _base);
                    double phase = step * index;
                    double c = Math.Cos(phase), sn = Math.Sin(phase);
                    mixed[2 * t] = (float)((_buffer[j] * c) - (_buffer[j + 1] * sn));
                    mixed[(2 * t) + 1] = (float)((_buffer[j] * sn) + (_buffer[j + 1] * c));
                }
                job.Cursor += n;
                var resampled = job.Resampler is null ? mixed : job.Resampler.Process(mixed);
                int pairs = resampled.Length / 2;
                int skip = (int)Math.Min(job.Skip, pairs);
                job.Skip -= skip;
                if (pairs > skip)
                {
                    var samples = new Complex[pairs - skip];
                    for (int t = 0; t < samples.Length; t++)
                        samples[t] = new Complex(resampled[2 * (t + skip)], resampled[(2 * (t + skip)) + 1]);
                    job.Decoder.Push(samples);
                }
            }
            var cells = job.Decoder.Take();
            if (job.Decoder.Done)
                _frames.RemoveAt(i--);
            if (cells.Count > 0 || job.Decoder.Done)
                output.Add(new(job.Preamble, job.Decoder, cells, job.Decoder.Done, false));
        }
        return output;
    }

    /// <summary>Samples [first, last) mixed down by the offset, at <paramref name="outRate"/>; where the preamble starts in them.</summary>
    private Complex[] Extract(long first, long last, double start, double offsetHz, double outRate, out int preambleStart)
    {
        int n = (int)(last - first);
        var mixed = new float[2 * n];
        double step = -2 * Math.PI * offsetHz / _rate;
        for (int i = 0; i < n; i++)
        {
            int j = 2 * (int)(first + i - _base);
            double phase = step * (first + i);
            double c = Math.Cos(phase), s = Math.Sin(phase);
            mixed[2 * i] = (float)((_buffer[j] * c) - (_buffer[j + 1] * s));
            mixed[(2 * i) + 1] = (float)((_buffer[j] * s) + (_buffer[j + 1] * c));
        }

        float[] output;
        double delay = 0;
        if (Math.Abs(outRate - _rate) < 1)
        {
            output = mixed;
        }
        else
        {
            var (up, down) = Atsc3ChannelDecoder.Ratio(outRate / _rate);
            double nyquist = Math.Min(_rate, outRate) / 2;
            double occupied = outRate * 0.4220; // NoC_max / FFT size / 2: the widest preamble
            var resampler = new RationalResampler(up, down, _rate, Math.Min(occupied, 0.97 * nyquist));
            output = resampler.Process(mixed);
            delay = resampler.GroupDelayOutputSamples;
        }

        preambleStart = (int)Math.Round(((start - (first / _rate)) * outRate) + delay);
        var result = new Complex[output.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = new Complex(output[2 * i], output[(2 * i) + 1]);
        return result;
    }

    /// <summary>The message the channel list shows for a preamble's L1 signalling.</summary>
    public static DecodedMessage ToMessage(PreambleDecode d, BootstrapInfo info, DateTimeOffset time, double frequencyHz, string source)
    {
        var inv = CultureInfo.InvariantCulture;
        var b = d.Basic;
        var p = info.Preamble!;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Preamble", $"{d.Symbols.ToString(inv)} symbol{(d.Symbols == 1 ? "" : "s")}, {p.FftName} {p.GuardIntervalName}, pilots every {p.PilotDx.ToString(inv)} carriers"
                + (b.PreambleReducedCarriers != 0 ? $", carriers reduced by {b.PreambleReducedCarriers.ToString(inv)} after the first symbol" : "")),
            new("L1-Basic", $"version {b.Version.ToString(inv)}, FEC mode {p.L1BasicMode.ToString(inv)} ({p.L1BasicConstellation})"),
            new("Frame length", b.FrameLengthMode == 0
                ? $"{(b.FrameLength * 5).ToString(inv)} ms, {b.ExcessSamplesPerSymbol.ToString(inv)} excess samples per symbol"
                : $"symbol aligned, time offset {b.TimeOffset.ToString(inv)}, {b.AdditionalSamples.ToString(inv)} additional samples"),
            new("Subframes", b.Subframes.ToString(inv)),
            new("LLS", b.LlsFlag ? "present in this frame" : "not in this frame"),
            new("PAPR reduction", L1Names.Papr(b.PaprReduction)),
            new("Return channel", b.ReturnChannelFlag ? "yes (A/323 dedicated return channel)" : "no"),
            new("Time information", L1Names.TimeInfo(b.TimeInfoFlag)),
            new("L1-Detail", $"{b.L1DetailSizeBytes.ToString(inv)} bytes, FEC mode {(b.DetailMode?.ToString(inv) ?? "reserved")}, {b.L1DetailTotalCells.ToString(inv)} cells"
                + (b.L1DetailAdditionalParityMode != 0 ? $", additional parity K = {b.L1DetailAdditionalParityMode.ToString(inv)} (not used)" : "")),
            new("Preamble SNR", $"{d.SnrDb.ToString("0.0", inv)} dB"),
        };

        string summary;
        if (d.Detail is { } detail)
        {
            fields.Add(new("Broadcast stream ID", $"0x{detail.Bsid:X4}"));
            if (b.TimeInfoFlag != 0)
            {
                long nanoseconds = (detail.TimeMsec * 1_000_000L) + (detail.TimeUsec * 1_000L) + detail.TimeNsec;
                var utc = DateTimeOffset.UnixEpoch.AddSeconds(detail.TimeSec - 37).AddTicks(nanoseconds / 100);
                fields.Add(new("Bootstrap sent at", $"{detail.TimeSec.ToString(inv)}.{nanoseconds.ToString("000000000", inv)} s TAI (PTP); {utc.ToString("yyyy-MM-dd HH:mm:ss.fff", inv)} UTC taking TAI − UTC = 37 s"));
            }
            if (detail.NumRf > 0)
                fields.Add(new("Channel bonding", $"with {string.Join(", ", detail.BondedBsids.Select(x => $"0x{x:X4}"))}"));
            for (int s = 0; s < detail.Subframes.Count; s++)
            {
                var sub = detail.Subframes[s];
                fields.Add(new($"Subframe {s.ToString(inv)}", sub.Describe()));
                foreach (var plp in sub.Plps)
                    fields.Add(new($"PLP {plp.Id.ToString(inv)}", plp.Describe()));
            }
            int plps = detail.Subframes.Sum(s => s.Plps.Count);
            var lls = detail.Subframes.SelectMany(s => s.Plps).Where(x => x.LlsFlag).Select(x => x.Id.ToString(inv)).ToList();
            summary = $"ATSC 3.0 L1: BSID 0x{detail.Bsid:X4}, {detail.Subframes.Count.ToString(inv)} subframe{(detail.Subframes.Count == 1 ? "" : "s")}, "
                + $"{plps.ToString(inv)} PLP{(plps == 1 ? "" : "s")}"
                + (lls.Count > 0 ? $", LLS in PLP {string.Join(", ", lls)}" : "")
                + $", first subframe {detail.Subframes[0].Describe().Split(',')[0]}";
        }
        else
        {
            fields.Add(new("L1-Detail problem", d.DetailProblem ?? "not read"));
            summary = $"ATSC 3.0 L1-Basic: {b.Subframes.ToString(inv)} subframe{(b.Subframes == 1 ? "" : "s")}, first {L1Names.Fft(b.FirstSubFftSize)} {L1Names.GuardInterval(b.FirstSubGuardInterval)}; L1-Detail not read ({d.DetailProblem})";
        }

        var raw = string.Concat(b.ToBits().Chunk(8).Select(c => c.Aggregate(0, (a, x) => (a << 1) | x).ToString("X2", inv)));
        return new DecodedMessage(Atsc3DecoderMode.ModeId, time, frequencyHz, source, summary, fields, $"L1-Basic: {raw}", d.SnrDb);
    }

    /// <summary>What decides whether the L1 changed: everything but the time fields.</summary>
    public static string Signature(PreambleDecode d)
    {
        var b = d.Basic;
        var basic = string.Concat(b.ToBits().Select(x => (char)('0' + x)));
        if (d.Detail is not { } detail)
            return basic + "|" + d.DetailProblem;
        var copy = L1Detail.Parse(detail.ToBits(b), b)!;
        copy.TimeSec = copy.TimeMsec = copy.TimeUsec = copy.TimeNsec = 0;
        return basic + "|" + string.Concat(copy.ToBits(b).Select(x => (char)('0' + x)));
    }
}
