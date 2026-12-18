using FlexDecoder.Dsp;
using FlexDecoder.Modes.Ale;
using FlexDecoder.Modes.Fsk.Dsc;
using FlexDecoder.Modes.Fsk.Rtty;
using FlexDecoder.Modes.Fsk.Sitor;
using FlexDecoder.Modes.Ft8;
using FlexDecoder.Modes.Hfdl;
using FlexDecoder.Modes.Pactor;
using FlexDecoder.Modes.Psk;
using FlexDecoder.Modes.Stanag;
using FlexDecoder.Modes.Wefax;

namespace FlexDecoder.Simulation;

/// <summary>One synthetic signal: complex baseband centred on the signal, and where such a signal is found.</summary>
/// <param name="Type">Signature id it should be identified as.</param>
/// <param name="CentreHz">Absolute signal centre (signal frequency for the identifier's frequency prior).</param>
public sealed record SyntheticSignal(string Type, float[] Iq, double CentreHz);

/// <summary>
/// Every signal type the identifier knows, with random content, at <see cref="Rate"/>. The
/// decodable modes use their own encoders, so a trial decode (or a decoder fed the Signal
/// Simulator) decodes them. Used by the identifier tests and the Signal Simulator.
/// </summary>
public static class SyntheticSignals
{
    public const double Rate = 24_000;

    public static readonly string[] Types =
    [
        "hfdl", "ale2g", "rtty45", "rtty50", "navtex", "dsc", "sitora", "pactor1", "wefax", "cw", "carrier",
        "psk31", "ft8", "ft4", "stanag4285", "milstd110a", "stanag4538", "drm", "ssb", "link11clew", "pactor2", "pactor3", "pactor4", "fsk100", "fsk200",
    ];

    /// <summary>Link-11 CLEW tones (audio, Hz): the 605 Hz Doppler tone, 935–2365 Hz and 2915 Hz, all on a 110 Hz grid.</summary>
    private static readonly double[] Link11Tones = [605, .. Enumerable.Range(0, 14).Select(k => 935.0 + (110 * k)), 2915];

    private const string Text = "THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG 0123456789 ";

    /// <summary>A keyboard QSO as PSK31 operators type it (about 20 s at 31.25 Bd).</summary>
    private const string PskText = "cq cq cq de test station test station pse k\nthe quick brown fox jumps over the lazy dog\n";

    /// <summary>Interference the identifier must not take for a signal (not in <see cref="Types"/>).</summary>
    public static readonly string[] Interference = ["noise", "spurs", "buzz"];

    /// <summary>A name for the user.</summary>
    public static string NameOf(string type) => type switch
    {
        "hfdl" => "HFDL (aircraft data link)",
        "ale2g" => "ALE 2G",
        "rtty45" => "RTTY 45.45 Bd / 170 Hz",
        "rtty50" => "RTTY 50 Bd / 450 Hz",
        "navtex" => "NAVTEX (SITOR-B)",
        "dsc" => "DSC call",
        "sitora" => "SITOR-A (ARQ)",
        "pactor1" => "PACTOR-I",
        "wefax" => "WEFAX (weather fax)",
        "cw" => "CW (Morse)",
        "carrier" => "Carrier",
        "psk31" => "PSK31",
        "ft8" => "FT8",
        "ft4" => "FT4",
        "stanag4285" => "STANAG 4285",
        "milstd110a" => "MIL-STD-188-110A",
        "stanag4538" => "3G ALE (STANAG 4538)",
        "drm" => "DRM",
        "ssb" => "SSB voice",
        "link11clew" => "Link-11 CLEW",
        "pactor2" => "PACTOR-II",
        "pactor3" => "PACTOR-III",
        "pactor4" => "PACTOR-IV",
        "fsk100" => "FSK 100 Bd / 850 Hz",
        "fsk200" => "FSK 200 Bd / 850 Hz",
        "noise" => "Noise hump (interference)",
        "spurs" => "Birdies (receiver spurs)",
        "buzz" => "Power-line buzz",
        _ => type,
    };

    /// <summary>Mean power while the signal is on (bursty signals are quoted by their burst power).</summary>
    public static double OnPower(float[] iq)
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

    public static SyntheticSignal Make(string type, double seconds, Random random)
    {
        var n = (int)(seconds * Rate);
        return type switch
        {
            "noise" => new(type, NoiseHump(n, 2500, random), 7_000_000),
            "spurs" => new(type, Spurs(n, random), 7_000_000),
            "buzz" => new(type, Buzz(n, random), 7_000_000),
            "hfdl" => new(type, Hfdl(n, random), 8_977_000 + 1440),
            "ale2g" => new(type, Ale(n, random), 7_102_000 + AleSignal.BandCentreHz),
            "rtty45" => new(type, Fit(FskModulator.Modulate(RttyEncoder.EncodeHalfBits(Repeat(n / Rate * 7)), Rate, 2 * 45.45, 170), n, random), 14_085_000),
            "rtty50" => new(type, Fit(FskModulator.Modulate(RttyEncoder.EncodeHalfBits(Repeat(n / Rate * 8)), Rate, 100, 450), n, random), 10_100_800),
            "navtex" => new(type, Fit(FskModulator.Modulate(SitorBEncoder.Encode(Repeat(n / Rate * 8)), Rate, 100, 170), n, random), 518_000),
            "dsc" => new(type, Dsc(n, random), 8_414_500),
            "sitora" => new(type, Bursts(n, 0.21, 0.45, 100, 170, random), 8_436_000),
            "pactor1" => new(type, Fit(PactorEncoder.ArqExchange("DL0ABC", Repeat(n / Rate * 15), slaveAmplitude: 0.3).ToIq(Rate), n, random), 14_105_000),
            "wefax" => new(type, Wefax(n, random), 7_880_000),
            "cw" => new(type, Cw(n, random), 7_025_000),
            "carrier" => new(type, Tone(n), 9_000_000),
            "psk31" => new(type, Fit(PskEncoder.Encode(string.Concat(Enumerable.Repeat(PskText, (int)(n / Rate / 20) + 2)), 31.25, Rate), n, random), 14_070_500),
            "ft8" => new(type, Ftx(n, random, FtxProtocol.Ft8), 14_075_500),
            "ft4" => new(type, Ftx(n, random, FtxProtocol.Ft4), 14_081_500),
            "stanag4285" => new(type, Stanag4285(n, random), 6_380_000 + 1800),
            "milstd110a" => new(type, MilStd110A(n, random), 7_500_000 + 1800), // arbitrary: no listed 110A frequencies
            "stanag4538" => new(type, Ale3G(n, random), 7_600_000 + 1800), // arbitrary: no listed 3G ALE frequencies
            "drm" => new(type, Drm(n, random), 9_570_000),
            "ssb" => new(type, Ssb(n, random), 14_250_000 + 1500),
            "link11clew" => new(type, ParallelTones(n, [.. Link11Tones.Select(t => t - 1760)], 75, 1, 1, random, unmodulated: 0), 8_050_000 + 1760),
            "pactor2" => new(type, ParallelTones(n, [-100, 100], 100, 0.96, 1.25, random, shaped: true), 14_110_000),
            "pactor3" => new(type, ParallelTones(n, [.. Enumerable.Range(0, 18).Select(k => (k - 8.5) * 120)], 100, 0.96, 1.25, random, shaped: true), 14_112_000),
            "pactor4" => new(type, Pactor4(n, random), 14_108_000),
            "fsk100" => new(type, Fit(FskModulator.Modulate(RttyEncoder.EncodeHalfBits(Repeat(n / Rate * 15)), Rate, 200, 850), n, random), 11_100_000),
            "fsk200" => new(type, Fit(FskModulator.Modulate(RttyEncoder.EncodeHalfBits(Repeat(n / Rate * 29)), Rate, 400, 850), n, random), 16_000_000),
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown synthetic type."),
        };
    }

    private static string Repeat(double characters)
    {
        var s = "";
        while (s.Length < characters + 10)
        {
            s += Text;
        }

        return s;
    }

    /// <summary>Exactly <paramref name="n"/> samples: a random-start cut, repeated if short.</summary>
    private static float[] Fit(float[] iq, int n, Random random)
    {
        var length = iq.Length / 2;
        var result = new float[2 * n];
        var start = length > n ? random.Next(length - n) : 0;
        for (var i = 0; i < n; i++)
        {
            var j = (start + i) % length;
            result[2 * i] = iq[2 * j];
            result[(2 * i) + 1] = iq[(2 * j) + 1];
        }

        return result;
    }

    private static float[] Hfdl(int n, Random random)
    {
        var result = new float[2 * n];
        var slot = 32.0 / 13;
        var modes = HfdlPhy.ModeByShift.Values.ToList();
        var busyUntil = 0;
        for (var t = 0.5 + (random.NextDouble() * 0.3); t < (n / Rate) - 0.5; t += slot)
        {
            // Long-interleaver bursts fill two slots: never overlap one with the next.
            if (random.NextDouble() < 0.35 || (int)(t * Rate) < busyUntil)
            {
                continue;
            }

            // Ground-station squitters (a real frame, so the trial decode can read it) and random aircraft frames.
            var squitter = random.Next(2) == 0;
            var mode = squitter ? new HfdlMode(1200, false) : modes[random.Next(modes.Count)];
            var octets = squitter ? SquitterOctets(mode) : HfdlBurstEncoder.TestFrame(mode, random);
            var burst = new RationalResampler(2, 1, 12_000, 1_500).Process(HfdlBurstEncoder.Modulate(octets, mode));
            var power = HfChannelSimulator.MeanPower(burst);
            var scale = (float)(1 / Math.Sqrt(power));
            var at = (int)(t * Rate);
            busyUntil = at + (burst.Length / 2);
            for (var i = 0; i < burst.Length / 2 && at + i < n; i++)
            {
                result[2 * (at + i)] += burst[2 * i] * scale;
                result[(2 * (at + i)) + 1] += burst[(2 * i) + 1] * scale;
            }
        }

        return result;
    }

    private const string Squitter =
        "10845F5600000000000000000000001F000000005012400100020100005012000000000000002010FE283FFEF100FEFEFEFEFEFE00344001008F060000990100430800";

    private static byte[] SquitterOctets(HfdlMode mode)
    {
        var octets = new byte[mode.EncoderBits / 8];
        Convert.FromHexString(Squitter).CopyTo(octets, 0);
        return octets;
    }

    private static float[] Ale(int n, Random random)
    {
        var codec = new AleWordCodec();
        var symbol = (int)Math.Round(Rate * AleSignal.SymbolSeconds);
        var result = new float[2 * n];
        double phase = 0;
        var i = 0;
        while (i < n)
        {
            var word = (random.Next(8) << 21) | random.Next(1 << 21);
            foreach (var tone in AleWordCodec.BitsToTones(codec.Encode(word)))
            {
                var hz = AleSignal.ToneHz(tone) - AleSignal.BandCentreHz;
                for (var s = 0; s < symbol && i < n; s++, i++)
                {
                    result[2 * i] = (float)Math.Cos(phase);
                    result[(2 * i) + 1] = (float)Math.Sin(phase);
                    phase += 2 * Math.PI * hz / Rate;
                }
            }
        }

        return result;
    }

    private static float[] Dsc(int n, Random random)
    {
        int[] distress = [112, 36, 61, 23, 45, 0, 105, 12, 53, 0, 80, 15, 12, 34, 109, 127];
        var call = FskModulator.Modulate(DscEncoder.Encode(distress), Rate, 100, 170);
        var result = new float[2 * n];
        var at = random.Next(Math.Max(1, n - (call.Length / 2) - (int)Rate)) + (int)(0.5 * Rate);
        for (var i = 0; i < call.Length / 2 && at + i < n; i++)
        {
            result[2 * (at + i)] = call[2 * i];
            result[(2 * (at + i)) + 1] = call[(2 * i) + 1];
        }

        return result;
    }

    private static float[] Bursts(int n, double on, double period, double baud, double shift, Random random)
    {
        var bits = Enumerable.Range(0, (int)(n / Rate * baud) + 10).Select(_ => random.Next(2) == 1).ToList();
        var fsk = FskModulator.Modulate(bits, Rate, baud, shift);
        var offset = random.NextDouble() * period;
        for (var i = 0; i < n; i++)
        {
            var t = (i / Rate) + offset;
            if (t % period > on)
            {
                fsk[2 * i] = 0;
                fsk[(2 * i) + 1] = 0;
            }
        }

        return fsk[..(2 * n)];
    }

    private static float[] Wefax(int n, Random random)
    {
        var width = WefaxSignal.PixelsPerLine(576);
        var lines = new List<byte[]>();
        // Isobars round a centre, meridians at uneven spacing (a projection), scattered text.
        var cx = random.Next(width);
        var meridians = new List<int>();
        for (var x = random.Next(100); x < width; x += 150 + random.Next(120))
        {
            meridians.Add(x);
        }

        for (var y = 0; y < (int)(n / Rate * 2) + 4; y++)
        {
            var row = new byte[width];
            for (var x = 0; x < width; x++)
            {
                var r = Math.Sqrt(Math.Pow((x - cx) / 3.0, 2) + Math.Pow(y - 10, 2));
                var black = r % 25 < 1.5 || meridians.Any(m => Math.Abs(m - x - (y / 4)) < 2) || random.NextDouble() < 0.01;
                row[x] = (byte)(black ? 0 : 255);
            }

            lines.Add(row);
        }

        return Fit(WefaxEncoder.Encode(lines, Rate, startTone: false, phasingSeconds: 0, stopTone: false, leadSeconds: 0, tailSeconds: 0), n, random);
    }

    private static float[] Cw(int n, Random random)
    {
        var dot = 1.2 / (16 + random.Next(12));
        var keyed = new List<bool>();
        while (keyed.Count * dot < n / Rate)
        {
            for (var element = 0; element < 1 + random.Next(4); element++)
            {
                keyed.AddRange(Enumerable.Repeat(true, random.Next(2) == 0 ? 1 : 3));
                keyed.Add(false);
            }

            keyed.AddRange(Enumerable.Repeat(false, random.Next(3) == 0 ? 6 : 2));
        }

        var result = new float[2 * n];
        var edge = 0.005 * Rate;
        for (var i = 0; i < n; i++)
        {
            var k = (int)(i / Rate / dot);
            if (k >= keyed.Count || !keyed[k])
            {
                continue;
            }

            var into = i - (k * dot * Rate);
            var left = ((k + 1) * dot * Rate) - i;
            var a = Math.Min(1, Math.Min(k > 0 && keyed[k - 1] ? 1 : into / edge, k + 1 < keyed.Count && keyed[k + 1] ? 1 : left / edge));
            result[2 * i] = (float)a;
        }

        return result;
    }

    private static float[] Tone(int n)
    {
        var result = new float[2 * n];
        for (var i = 0; i < n; i++)
        {
            result[2 * i] = 1;
        }

        return result;
    }

    /// <summary>Real FT8 or FT4 transmissions back to back, centred on the tones.</summary>
    private static float[] Ftx(int n, Random random, FtxProtocol protocol)
    {
        string[] messages = ["CQ K1ABC FN42", "K1ABC W9XYZ EN37", "W9XYZ K1ABC -11", "K1ABC W9XYZ R-09", "W9XYZ K1ABC RR73"];
        var centre = -(protocol.ToneCount - 1) / 2.0 * protocol.ToneSpacingHz;
        var parts = new List<float>();
        while (parts.Count < 2 * n)
        {
            var tones = protocol.Tones(Ft8Message.Pack(messages[random.Next(messages.Length)])!);
            parts.AddRange(Ft8Waveform.Generate(protocol, tones, Rate, centre, random.NextDouble() * 6));
        }

        return Fit([.. parts], n, random);
    }

    /// <summary>
    /// STANAG 4285 from the real encoder: random (encrypted-like) data at 600 bps, short
    /// interleaver, joined part way through the transmission.
    /// </summary>
    private static float[] Stanag4285(int n, Random random)
    {
        var mode = new Stanag4285Mode(600);
        var seconds = (n / Rate) + 3;
        var bits = Enumerable.Range(0, (int)(seconds * mode.BitRate)).Select(_ => (byte)random.Next(2)).ToArray();
        var iq = Stanag4285Encoder.Transmit(mode, bits, Rate);
        var skip = (int)(Rate * (1 + random.NextDouble()));
        return Normalise(iq[(2 * skip)..][..(2 * n)]);
    }

    /// <summary>
    /// MIL-STD-188-110A at 600 bps, short interleaver, random data: the end of one transmission,
    /// then the next from its preamble (so a trial decode can read the rate) after 0.2–1 s.
    /// </summary>
    private static float[] MilStd110A(int n, Random random)
    {
        var mode = new MilStd110AMode(600, MilStd110AInterleave.Short);
        byte[] Bits() => [.. Enumerable.Range(0, (int)(((n / Rate) + 2) * mode.BitRate)).Select(_ => (byte)random.Next(2))];
        var before = MilStd110AEncoder.Transmit(mode, Bits(), Rate);
        var lead = (int)(Rate * (0.2 + (0.8 * random.NextDouble())));
        float[] iq = [.. before[^(2 * lead)..], .. MilStd110AEncoder.Transmit(mode, Bits(), Rate)];
        return Normalise(iq[..(2 * n)]);
    }

    /// <summary>
    /// 3G ALE link set-up: random calls and handshakes, one BW0 burst (613 ms) per 800 ms slot,
    /// some slots empty.
    /// </summary>
    private static float[] Ale3G(int n, Random random)
    {
        var iq = new List<float>();
        var lead = (int)(Rate * 0.8 * random.NextDouble());
        iq.AddRange(new float[2 * lead]);
        var slot = (int)(Rate * 0.8);
        while (iq.Count < 2 * n)
        {
            Ale3GPdu pdu = random.Next(3) switch
            {
                0 => new Ale3GCall(random.Next(60), random.Next(4), random.Next(1 << 11)),
                1 => new Ale3GHandshake(random.Next(64), random.Next(2), random.Next(128)),
                _ => new Ale3GScanningCall(random.Next(1 << 11)),
            };
            var burst = random.Next(4) == 0 ? new float[2 * slot] : Ale3GEncoder.Transmit([(pdu, true, 0.0)], Rate);
            iq.AddRange(burst);
            iq.AddRange(new float[2 * slot - burst.Length]);
        }

        return Normalise([.. iq.Take(2 * n)]);
    }

    /// <summary>
    /// PACTOR-IV at speed levels 5–10: one RRC-shaped carrier at 1800 Bd, about 2.4 kHz wide
    /// (roll-off 1/3), random data in BPSK, QPSK, 8PSK, 16QAM or 32QAM, one level per capture.
    /// The ARQ cycle is not published for PACTOR-IV; the PACTOR-III one is used (data packets of
    /// 0.96 s in the 1.25 s short cycle or 3.46 s in the 3.75 s long one: the same 0.29 s for the
    /// turn-round). Not modelled: levels 2–4 (DSSS with unpublished codes), the receiving side's
    /// acknowledgements, and any training symbols (unpublished).
    /// </summary>
    private static float[] Pactor4(int n, Random random)
    {
        const double baud = 1800;
        const int up = 3; // shaped at 72 kHz, 40 samples a symbol, then taken down to Rate
        var sps = (int)(Rate * up / baud);
        var (cycle, packet) = random.Next(2) == 0 ? (1.25, 0.96) : (3.75, 3.46);
        var points = random.Next(6) switch
        {
            0 => Psk(2),
            1 => Psk(4),
            2 => Psk(8),
            3 => Qam16(),
            _ => Qam32(),
        };

        var symbols = (int)Math.Ceiling(n / Rate * baud) + 16;
        var offset = random.NextDouble() * cycle;
        var impulses = new float[2 * symbols * sps];
        for (var s = 0; s < symbols; s++)
        {
            if (((s / baud) + offset) % cycle > packet)
            {
                continue;
            }

            var p = points[random.Next(points.Length)];
            impulses[2 * s * sps] = (float)p.Real;
            impulses[(2 * s * sps) + 1] = (float)p.Imaginary;
        }

        var taps = FirDesign.RootRaisedCosine(sps, 1.0 / 3, 8);
        var shaped = new float[impulses.Length / up + 2];
        var count = new ComplexFirDecimator(taps, up).Process(impulses, shaped);
        return Normalise(shaped[..(2 * Math.Min(count, n))].Concat(new float[2 * Math.Max(0, n - count)]).ToArray());

        static System.Numerics.Complex[] Psk(int m) =>
            [.. Enumerable.Range(0, m).Select(k => System.Numerics.Complex.FromPolarCoordinates(1, (2 * Math.PI * k / m) + (m == 4 ? Math.PI / 4 : 0)))];

        static System.Numerics.Complex[] Qam16() =>
            [.. from i in new[] { -3, -1, 1, 3 } from q in new[] { -3, -1, 1, 3 } select new System.Numerics.Complex(i, q)];

        // 32-cross: the 6 x 6 square without its corners.
        static System.Numerics.Complex[] Qam32() =>
            [.. from i in new[] { -5, -3, -1, 1, 3, 5 } from q in new[] { -5, -3, -1, 1, 3, 5 } where Math.Abs(i) + Math.Abs(q) < 10 select new System.Numerics.Complex(i, q)];
    }

    /// <summary>OFDM like DRM robustness mode B: 512-point symbols with a 128-sample guard at 24 kHz, ±103 carriers.</summary>
    /// <summary>
    /// Tones side by side, each DQPSK at <paramref name="baud"/> (phase steps at symbol edges), on
    /// for <paramref name="on"/> s of every <paramref name="period"/> s. Tone index
    /// <paramref name="unmodulated"/> (if any) keeps its phase, like Link-11's Doppler tone.
    /// </summary>
    private static float[] ParallelTones(int n, double[] tonesHz, double baud, double on, double period, Random random, int? unmodulated = null,
        bool shaped = false)
    {
        var result = new float[2 * n];
        var phases = tonesHz.Select(_ => random.NextDouble() * 2 * Math.PI).ToArray();
        var samplesPerSymbol = Rate / baud;
        var offset = random.NextDouble() * period;
        var symbol = -1;
        for (var i = 0; i < n; i++)
        {
            var s = (int)(i / samplesPerSymbol);
            if (s != symbol)
            {
                symbol = s;
                for (var k = 0; k < phases.Length; k++)
                {
                    if (k != unmodulated)
                    {
                        phases[k] += (Math.PI / 4) + (Math.PI / 2 * random.Next(4));
                    }
                }
            }

            if (((i / Rate) + offset) % period > on)
            {
                continue;
            }

            double re = 0, im = 0;
            for (var k = 0; k < tonesHz.Length; k++)
            {
                var a = (2 * Math.PI * tonesHz[k] * i / Rate) + phases[k];
                re += Math.Cos(a);
                im += Math.Sin(a);
            }

            // Shaped: each symbol rises and falls as a sine half-cycle, which keeps the spectrum narrow.
            var gain = shaped ? Math.Sin(Math.PI * ((i / samplesPerSymbol) - s)) : 1;
            result[2 * i] = (float)(gain * re);
            result[(2 * i) + 1] = (float)(gain * im);
        }

        return Normalise(result);
    }

    private static float[] Drm(int n, Random random)
    {
        const int size = 512;
        const int guard = 128;
        var fft = new Fft(size);
        var result = new float[2 * n];
        var buffer = new float[2 * size];
        for (var at = 0; at < n; at += size + guard)
        {
            Array.Clear(buffer);
            for (var k = -103; k <= 103; k++)
            {
                if (k == 0)
                {
                    continue;
                }

                var bin = (k + size) % size;
                var angle = (Math.PI / 4) + (Math.PI / 2 * random.Next(4));

                // Inverse transform by the forward one on conjugated input.
                buffer[2 * bin] = (float)Math.Cos(angle);
                buffer[(2 * bin) + 1] = -(float)Math.Sin(angle);
            }

            fft.Forward(buffer);
            for (var i = 0; i < size + guard && at + i < n; i++)
            {
                var j = (i - guard + size) % size;
                result[2 * (at + i)] = buffer[2 * j];
                result[(2 * (at + i)) + 1] = -buffer[(2 * j) + 1];
            }
        }

        return Normalise(result);
    }

    /// <summary>Speech-like USB: voiced harmonics of a gliding pitch through two formants, in syllables.</summary>
    private static float[] Ssb(int n, Random random)
    {
        var result = new float[2 * n];
        var pitch = 110 + (60 * random.NextDouble());
        var phases = new double[40];
        var syllableEnd = 0;
        double level = 0, f1 = 600, f2 = 1600;
        for (var i = 0; i < n; i++)
        {
            if (i >= syllableEnd)
            {
                var talking = random.NextDouble() < 0.75;
                level = talking ? 0.5 + random.NextDouble() : 0;
                syllableEnd = i + (int)(Rate * (0.08 + (0.25 * random.NextDouble())));
                f1 = 300 + (600 * random.NextDouble());
                f2 = 1000 + (1500 * random.NextDouble());
                pitch = Math.Clamp(pitch + (20 * (random.NextDouble() - 0.5)), 90, 220);
            }

            double re = 0, im = 0;
            for (var h = 1; h < phases.Length; h++)
            {
                var hz = h * pitch;
                if (hz is < 300 or > 2800)
                {
                    continue;
                }

                phases[h] += 2 * Math.PI * hz / Rate;
                var a = Math.Exp(-Math.Pow((hz - f1) / 250, 2)) + (0.6 * Math.Exp(-Math.Pow((hz - f2) / 350, 2))) + 0.05;
                re += a * Math.Cos(phases[h]);
                im += a * Math.Sin(phases[h]);
            }

            // Shift so the 300–2800 Hz audio band is centred on 0 Hz.
            var shift = -2 * Math.PI * 1500 * i / Rate;
            var c = Math.Cos(shift);
            var s = Math.Sin(shift);
            result[2 * i] = (float)(level * ((re * c) - (im * s)));
            result[(2 * i) + 1] = (float)(level * ((re * s) + (im * c)));
        }

        return Normalise(result);
    }

    private static float[] Normalise(float[] iq)
    {
        var scale = (float)(1 / Math.Sqrt(Math.Max(1e-12, HfChannelSimulator.MeanPower(iq))));
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] *= scale;
        }

        return iq;
    }

    /// <summary>Band-limited Gaussian noise about <paramref name="width"/> wide, unit power.</summary>
    private static float[] NoiseHump(int n, double width, Random random)
    {
        var taps = Math.Max(1, (int)(Rate / width));
        var raw = new float[2 * (n + taps)];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = (float)Gauss(random);
        }

        var result = new float[2 * n];
        double sr = 0, si = 0;
        for (var i = 0; i < n + taps; i++)
        {
            sr += raw[2 * i];
            si += raw[(2 * i) + 1];
            if (i >= taps)
            {
                sr -= raw[2 * (i - taps)];
                si -= raw[(2 * (i - taps)) + 1];
                var o = i - taps;
                result[2 * o] = (float)(sr / Math.Sqrt(2 * taps));
                result[(2 * o) + 1] = (float)(si / Math.Sqrt(2 * taps));
            }
        }

        return result;
    }

    /// <summary>A family of steady tones 250 Hz apart, one wandering a little: receiver birdies.</summary>
    private static float[] Spurs(int n, Random random)
    {
        var result = new float[2 * n];
        double[] offsets = [-500, -250, 0, 250, 500];
        double[] levels = [0.3, 0.6, 1, 0.5, 0.25];
        var phases = offsets.Select(_ => random.NextDouble() * 2 * Math.PI).ToArray();
        for (var i = 0; i < n; i++)
        {
            double re = 0, im = 0;
            for (var k = 0; k < offsets.Length; k++)
            {
                var wobble = k == 2 ? 4 * Math.Sin(2 * Math.PI * 0.3 * i / Rate) : 0;
                phases[k] += 2 * Math.PI * (offsets[k] + wobble) / Rate;
                re += levels[k] * Math.Cos(phases[k]);
                im += levels[k] * Math.Sin(phases[k]);
            }

            result[2 * i] = (float)(re / 1.3);
            result[(2 * i) + 1] = (float)(im / 1.3);
        }

        return result;
    }

    /// <summary>Noise 3 kHz wide switched on for 15 % of every 10 ms: power-line buzz.</summary>
    private static float[] Buzz(int n, Random random)
    {
        var noise = NoiseHump(n, 3000, random);
        for (var i = 0; i < n; i++)
        {
            var on = ((i * 100.0 / Rate) % 1) < 0.15;
            noise[2 * i] *= on ? 2.5f : 0;
            noise[(2 * i) + 1] *= on ? 2.5f : 0;
        }

        return noise;
    }

    private static double Gauss(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}
