using System.Text.RegularExpressions;
using FlexDecoder.Dsp;

namespace FlexDecoder.Identify;

/// <summary>An RS-ID tag heard in a capture: the sending station's own statement of its mode.</summary>
/// <param name="Code">The 12-bit mode code.</param>
/// <param name="Tag">The code's tag as fldigi lists it (OLIVIA_8_500).</param>
/// <param name="SignatureId">The FlexDecoder signature for that mode, if there is one.</param>
/// <param name="FrequencyHz">The announced mode's centre (the tag's 8th tone), RF Hz.</param>
/// <param name="Offset">When the tag starts, from the start of the capture.</param>
/// <param name="Errors">Symbols of the 15 that disagreed with the codeword.</param>
/// <param name="Reversed">The tones run downwards (sent on LSB, or with the sideband reversed).</param>
public sealed record RsIdTag(int Code, string Tag, string? SignatureId, double FrequencyHz, TimeSpan Offset, int Errors, bool Reversed)
{
    /// <summary>A name for the user ("Olivia 8/500", "BPSK31").</summary>
    public string Name => RsId.DisplayName(Tag);
}

/// <summary>
/// The Reed-Solomon mode identifier (RS-ID, Patrick Lindecker F6CTE, 2006), sent by MULTIPSK and
/// fldigi before a transmission: 15 MFSK symbols of 4 bits, 16 tones 11025/1024 = 10.766 Hz apart,
/// 1024/11025 = 92.88 ms each (1.39 s, 172 Hz wide). The 15 symbols are a codeword of an RS(15,3)
/// code over GF(16) carrying the 12-bit mode code; any two codewords differ in at least 13 symbols,
/// so a tag found with a few symbols wrong is still certain. It is detectable at about −16 dB SNR
/// in 3 kHz, below most of the modes it announces.
/// </summary>
public static class RsId
{
    public const double ReferenceRate = 11025;
    public const int Symbols = 15;
    public const int Tones = 16;
    public const double ToneSpacingHz = ReferenceRate / 1024;
    public const double SymbolSeconds = 1024 / ReferenceRate;
    public const double BandwidthHz = Tones * ToneSpacingHz;

    /// <summary>A tag may have this many of its 15 symbols wrong (the code corrects 6).</summary>
    public const int MaxErrors = 3;

    /// <summary>
    /// Fewer different tones than this is a carrier or an FSK signal, not a tag. Every codeword uses
    /// at least 5 but THOR25's (713), which is one tone 15 times: a carrier, so it is never reported.
    /// </summary>
    public const int MinTones = 5;

    /// <summary>
    /// The mode codes, as MULTIPSK and fldigi assign them (fldigi's two lists; the second is sent
    /// after an escape tag, code 6, which like end-of-transmission, 263, names no mode and is left
    /// out). The signature id maps a code to the FlexDecoder signature of that mode.
    /// </summary>
    public static readonly IReadOnlyList<(int Code, string Tag, string? SignatureId)> Codes =
    [
        (1, "BPSK31", "psk31"), (110, "QPSK31", null), (2, "BPSK63", "psk63"), (3, "QPSK63", null),
        (4, "BPSK125", "psk125"), (5, "QPSK125", null), (126, "BPSK250", null), (127, "QPSK250", null), (173, "BPSK500", null),
        (183, "PSK125R", null), (186, "PSK250R", null), (187, "PSK500R", null),
        (7, "PSKFEC31", null), (8, "PSK10", null),
        (9, "MT63_500_LG", null), (10, "MT63_500_ST", null), (11, "MT63_500_VST", null),
        (12, "MT63_1000_LG", null), (13, "MT63_1000_ST", null), (14, "MT63_1000_VST", null),
        (15, "MT63_2000_LG", null), (17, "MT63_2000_ST", null), (18, "MT63_2000_VST", null),
        (19, "PSKAM10", null), (20, "PSKAM31", null), (21, "PSKAM50", null),
        (22, "PSK63F", null), (23, "PSK220F", null), (24, "CHIP64", null), (25, "CHIP128", null),
        (26, "CW", "cw"),
        (27, "CCW_OOK_12", null), (28, "CCW_OOK_24", null), (29, "CCW_OOK_48", null),
        (30, "CCW_FSK_12", null), (31, "CCW_FSK_24", null), (33, "CCW_FSK_48", null),
        (34, "PACTOR1_FEC", "pactor1"),
        (113, "PACKET_110", null), (35, "PACKET_300", null), (36, "PACKET_1200", null),
        (37, "RTTY_ASCII_7", null), (38, "RTTY_ASCII_8", null), (39, "RTTY_45", "rtty45"), (40, "RTTY_50", "rtty50"), (41, "RTTY_75", null),
        (42, "AMTOR_FEC", "sitorb"),
        (43, "THROB_1", null), (44, "THROB_2", null), (45, "THROB_4", null),
        (46, "THROBX_1", null), (47, "THROBX_2", null), (146, "THROBX_4", null),
        (204, "CONTESTIA_4_125", null), (55, "CONTESTIA_4_250", null), (54, "CONTESTIA_4_500", null),
        (255, "CONTESTIA_4_1000", null), (254, "CONTESTIA_4_2000", null),
        (169, "CONTESTIA_8_125", null), (49, "CONTESTIA_8_250", null), (52, "CONTESTIA_8_500", null),
        (117, "CONTESTIA_8_1000", null), (247, "CONTESTIA_8_2000", null),
        (275, "CONTESTIA_16_250", null), (50, "CONTESTIA_16_500", null), (53, "CONTESTIA_16_1000", null), (259, "CONTESTIA_16_2000", null),
        (51, "CONTESTIA_32_1000", null), (201, "CONTESTIA_32_2000", null),
        (194, "CONTESTIA_64_500", null), (193, "CONTESTIA_64_1000", null), (191, "CONTESTIA_64_2000", null),
        (56, "VOICE", null),
        (60, "MFSK8", null), (57, "MFSK16", null), (147, "MFSK32", null), (148, "MFSK11", null), (152, "MFSK22", null),
        (61, "RTTYM_8_250", null), (62, "RTTYM_16_500", null), (63, "RTTYM_32_1000", null), (65, "RTTYM_8_500", null),
        (66, "RTTYM_16_1000", null), (67, "RTTYM_4_500", null), (68, "RTTYM_4_250", null), (119, "RTTYM_8_1000", null), (170, "RTTYM_8_125", null),
        (203, "OLIVIA_4_125", null), (75, "OLIVIA_4_250", null), (74, "OLIVIA_4_500", null), (229, "OLIVIA_4_1000", null), (238, "OLIVIA_4_2000", null),
        (163, "OLIVIA_8_125", null), (69, "OLIVIA_8_250", null), (72, "OLIVIA_8_500", null), (116, "OLIVIA_8_1000", null), (214, "OLIVIA_8_2000", null),
        (70, "OLIVIA_16_500", null), (73, "OLIVIA_16_1000", null), (234, "OLIVIA_16_2000", null),
        (71, "OLIVIA_32_1000", null), (221, "OLIVIA_32_2000", null), (211, "OLIVIA_64_2000", null),
        (76, "PAX", null), (77, "PAX2", null), (78, "DOMINOF", null), (79, "FAX", "wefax"), (81, "SSTV", null),
        (84, "DOMINOEX_4", null), (85, "DOMINOEX_5", null), (86, "DOMINOEX_8", null), (87, "DOMINOEX_11", null),
        (88, "DOMINOEX_16", null), (90, "DOMINOEX_22", null), (92, "DOMINOEX_4_FEC", null), (93, "DOMINOEX_5_FEC", null),
        (97, "DOMINOEX_8_FEC", null), (98, "DOMINOEX_11_FEC", null), (99, "DOMINOEX_16_FEC", null), (101, "DOMINOEX_22_FEC", null),
        (104, "FELD_HELL", null), (105, "PSK_HELL", null), (106, "HELL_80", null), (107, "FM_HELL_105", null), (108, "FM_HELL_245", null),
        (114, "MODE_141A", "ale2g"), (123, "DTMF", null), (125, "ALE400", null), (131, "FDMDV", null),
        (132, "JT65_A", null), (134, "JT65_B", null), (135, "JT65_C", null),
        (136, "THOR_4", null), (137, "THOR_8", null), (138, "THOR_16", null), (139, "THOR_5", null), (143, "THOR_11", null), (145, "THOR_22", null),
        (153, "CALL_ID", null),
        (155, "PACKET_PSK1200", null), (156, "PACKET_PSK250", null), (159, "PACKET_PSK63", null),
        (172, "MODE_188_110A_8N1", "milstd110a"),

        // Second list, after an escape tag.
        (450, "PSK63RX4", null), (457, "PSK63RX5", null), (458, "PSK63RX10", null), (460, "PSK63RX20", null), (462, "PSK63RX32", null),
        (467, "PSK125RX4", null), (497, "PSK125RX5", null), (513, "PSK125RX10", null), (519, "PSK125X12", null), (522, "PSK125RX12", null), (527, "PSK125RX16", null),
        (529, "PSK250RX2", null), (533, "PSK250RX3", null), (539, "PSK250RX5", null), (541, "PSK250X6", null), (545, "PSK250RX6", null), (551, "PSK250RX7", null),
        (553, "PSK500RX2", null), (558, "PSK500RX3", null), (564, "PSK500RX4", null), (566, "PSK500X2", null), (569, "PSK500X4", null),
        (570, "PSK1000", null), (580, "PSK1000R", null), (587, "PSK1000X2", null), (595, "PSK1000RX2", null), (604, "PSK800RX2", null), (610, "PSK800X2", null),
        (620, "MFSK64", null), (625, "MFSK128", null),
        (639, "THOR25X4", null), (649, "THOR50X1", null), (653, "THOR50X2", null), (658, "THOR100", null),
        (2119, "THOR32", null), (2156, "THOR44", null), (2157, "THOR56", null), (713, "THOR25", null),
        (662, "DOMINOEX_44", null), (681, "DOMINOEX_88", null), (687, "MFSK31", null),
        (691, "DOMINOEX_MICRO", null), (693, "THOR_MICRO", null), (1026, "MFSK64L", null), (1029, "MFSK128L", null),
        (1066, "8PSK125", null), (1071, "8PSK250", null), (1076, "8PSK500", null), (1047, "8PSK1000", null),
        (1037, "8PSK125F", null), (1038, "8PSK250F", null), (1043, "8PSK500F", null), (1078, "8PSK1000F", null), (1058, "8PSK1200F", null),
        (1239, "8PSK125FL", null), (2052, "8PSK250FL", null),
        (2053, "OFDM500F", null), (2094, "OFDM750F", null), (1171, "IFKP", null),
    ];

    /// <summary>Roots of the generator, in the order the encoder multiplies them in.</summary>
    private static readonly int[] Generator = [2, 4, 8, 9, 11, 15, 7, 14, 5, 10, 13, 3];

    private static readonly int[] Exp = new int[30];
    private static readonly int[] Log = new int[16];
    private static readonly byte[][] Codewords;

    /// <summary>
    /// Any three symbols of a codeword fix it (two codewords share at most two). For each of the five
    /// runs of three positions, the code whose codeword has those three values (−1 if none). With at
    /// most <see cref="MaxErrors"/> wrong symbols, two of the five runs are still right.
    /// </summary>
    private static readonly short[][] ByTriple;

    static RsId()
    {
        // GF(16) with x⁴ + x³ + 1.
        var v = 1;
        for (var i = 0; i < 15; i++)
        {
            Exp[i] = Exp[i + 15] = v;
            Log[v] = i;
            v <<= 1;
            if ((v & 0x10) != 0)
            {
                v ^= 0x19;
            }
        }

        Codewords = [.. Codes.Select(c => Encode(c.Code))];
        ByTriple = [.. Enumerable.Range(0, Symbols / 3).Select(_ => Enumerable.Repeat((short)-1, 4096).ToArray())];
        for (var c = 0; c < Codewords.Length; c++)
        {
            if (!Detectable(c))
            {
                continue;
            }

            for (var k = 0; k < ByTriple.Length; k++)
            {
                ByTriple[k][Triple(Codewords[c], k)] = (short)c;
            }
        }
    }

    private static int Triple(ReadOnlySpan<byte> s, int k) => (s[3 * k] << 8) | (s[(3 * k) + 1] << 4) | s[(3 * k) + 2];

    /// <summary>
    /// A tag's tone stands far above the other 15 bins (at −16 dB in 3 kHz it is still ~10 dB over
    /// them in its 5 Hz bin); noise rarely puts one bin this many times over the 16-bin mean.
    /// </summary>
    private const float PeakRatio = 4;

    /// <summary>Symbols of the 15 that must stand out so for the place to be worth decoding.</summary>
    private const int MinPeaks = Symbols - MaxErrors - 2;

    /// <summary>Whether the tag of the code at this index in <see cref="Codes"/> can be told from a carrier or an FSK signal.</summary>
    public static bool Detectable(int index) => Codewords[index].Distinct().Count() >= MinTones;

    private static int Mul(int a, int b) => a == 0 || b == 0 ? 0 : Exp[Log[a] + Log[b]];

    /// <summary>The 15 tone numbers (0–15, sent first to last) for a 12-bit mode code.</summary>
    public static byte[] Encode(int code)
    {
        // The code's three nibbles, high first, times the product of (x + g) over the generator roots.
        var s = new int[Symbols];
        s[0] = (code >> 8) & 0x0f;
        s[1] = (code >> 4) & 0x0f;
        s[2] = code & 0x0f;
        foreach (var g in Generator)
        {
            for (var j = Symbols - 1; j > 0; j--)
            {
                s[j] = s[j - 1] ^ Mul(s[j], g);
            }

            s[0] = Mul(s[0], g);
        }

        return [.. s.Select(x => (byte)x)];
    }

    /// <summary>"OLIVIA_8_500" → "Olivia 8/500", "DOMINOEX_11_FEC" → "DominoEX 11 FEC", "THOR_22" → "THOR 22".</summary>
    public static string DisplayName(string tag)
    {
        var m = Regex.Match(tag, @"^(OLIVIA|CONTESTIA|RTTYM)_(\d+)_(\d+)$");
        if (m.Success)
        {
            var family = m.Groups[1].Value switch { "OLIVIA" => "Olivia", "CONTESTIA" => "Contestia", _ => "RTTYM" };
            return $"{family} {m.Groups[2].Value}/{m.Groups[3].Value}";
        }

        return tag.Replace("MODE_", "").Replace('_', ' ').Replace("DOMINOEX", "DominoEX");
    }

    /// <summary>
    /// A tag as I/Q at <paramref name="rate"/>, its centre (8th tone) <paramref name="offsetHz"/> from 0 Hz,
    /// unit amplitude, preceded by <paramref name="silenceSymbols"/> symbols of silence.
    /// </summary>
    public static float[] Modulate(int code, double rate, double offsetHz, bool reversed = false, int silenceSymbols = 0)
    {
        var tones = Encode(code);
        var perSymbol = (int)Math.Round(SymbolSeconds * rate);
        var iq = new float[2 * perSymbol * (Symbols + silenceSymbols)];
        var phase = 0.0;
        var n = 2 * perSymbol * silenceSymbols;
        foreach (var t in tones)
        {
            var tone = reversed ? 15 - t : t;
            var step = 2 * Math.PI * (offsetHz + ((tone - 7) * ToneSpacingHz)) / rate;
            for (var i = 0; i < perSymbol; i++)
            {
                iq[n++] = (float)Math.Cos(phase);
                iq[n++] = (float)Math.Sin(phase);
                phase += step;
            }
        }

        return iq;
    }

    /// <summary>
    /// The best RS-ID tag whose centre lies between the two frequencies (with a tag's width to
    /// spare either side), or null. Both tone directions are tried.
    /// </summary>
    public static RsIdTag? Find(SignalCapture capture, double lowHz, double highHz)
    {
        if (capture.Seconds < Symbols * SymbolSeconds)
        {
            return null;
        }

        // A wide band (DRM, a noise hump) is searched in pieces the 11025 Hz working rate holds.
        RsIdTag? best = null;
        for (var low = lowHz; low < highHz; low += PieceHz)
        {
            var high = Math.Min(highHz, low + PieceHz);
            if (FindIn(capture, low, high) is { } tag && (best is null || tag.Errors < best.Errors))
            {
                best = tag;
            }
        }

        return best;
    }

    /// <summary>The widest band searched at once, Hz (tag centres; the tag's width is added either side).</summary>
    private const double PieceHz = 4000;

    private static RsIdTag? FindIn(SignalCapture capture, double lowHz, double highHz)
    {
        var margin = BandwidthHz;
        lowHz = Math.Max(lowHz - margin, capture.LowHz);
        highHz = Math.Min(highHz + margin, capture.HighHz);
        if (highHz - lowHz < BandwidthHz)
        {
            return null;
        }

        // Work at 11025 / d, the narrowest such rate that holds the band and the tag beyond its edges.
        var centre = (lowHz + highHz) / 2;
        var half = ((highHz - lowHz) / 2) + BandwidthHz;
        var d = 16;
        while (d > 1 && ReferenceRate / d < 2.2 * half)
        {
            d /= 2;
        }

        var rate = ReferenceRate / d;
        var (iq, sourceRate) = capture.Extract(centre, half, rate);
        var x = Resample(iq, sourceRate, rate);

        // Two-symbol Hamming windows every half symbol: bins 5.38 Hz apart, so the tones fall two bins apart.
        var size = 2048 / d;
        var hop = 512 / d;
        var frames = ((x.Length / 2) - size) / hop + 1;
        var needed = 2 * (Symbols - 1);
        if (frames <= needed)
        {
            return null;
        }

        var fft = new Fft(size);
        var window = new float[size];
        for (var i = 0; i < size; i++)
        {
            window[i] = (float)(0.54 - (0.46 * Math.Cos(2 * Math.PI * i / size)));
        }

        var power = new float[frames][];
        var buffer = new float[2 * size];
        for (var f = 0; f < frames; f++)
        {
            var at = 2 * f * hop;
            for (var i = 0; i < size; i++)
            {
                buffer[2 * i] = x[at + (2 * i)] * window[i];
                buffer[(2 * i) + 1] = x[at + (2 * i) + 1] * window[i];
            }

            fft.Forward(buffer);

            // Rearranged so bin k is (k − size/2) · rate / size from the extracted centre.
            var p = power[f] = new float[size];
            for (var k = 0; k < size; k++)
            {
                var b = (k + (size / 2)) % size;
                p[k] = (buffer[2 * b] * buffer[2 * b]) + (buffer[(2 * b) + 1] * buffer[(2 * b) + 1]);
            }
        }

        // Tone 0 in bin b puts the centre 7 tones (14 bins) higher; keep it inside the asked band.
        var binHz = rate / size;
        double CentreOf(int b) => centre + ((b - (size / 2)) * binHz) + (7 * ToneSpacingHz);
        var span = 2 * (Tones - 1);
        var bins = Enumerable.Range(0, size - span)
            .Where(b => CentreOf(b) >= lowHz + margin - ToneSpacingHz && CentreOf(b) <= highHz - margin + ToneSpacingHz)
            .ToArray();
        if (bins.Length == 0)
        {
            return null;
        }

        // The strongest of the 16 tone bins above each base bin, per frame, and whether it stands out.
        var strongest = new byte[frames][];
        var peaked = new bool[frames][];
        for (var f = 0; f < frames; f++)
        {
            var p = power[f];
            var row = strongest[f] = new byte[size];
            var peaks = peaked[f] = new bool[size];
            foreach (var b in bins)
            {
                var best = 0;
                var sum = p[b];
                for (var m = 1; m < Tones; m++)
                {
                    var v = p[b + (2 * m)];
                    sum += v;
                    if (v > p[b + (2 * best)])
                    {
                        best = m;
                    }
                }

                row[b] = (byte)best;
                peaks[b] = p[b + (2 * best)] * Tones >= PeakRatio * sum;
            }
        }

        RsIdTag? found = null;
        var score = double.MinValue;
        var symbols = new byte[Symbols];
        for (var f0 = 0; f0 + needed < frames; f0++)
        {
            foreach (var b in bins)
            {
                var peaks = 0;
                for (var i = 0; i < Symbols; i++)
                {
                    peaks += peaked[f0 + (2 * i)][b] ? 1 : 0;
                }

                if (peaks < MinPeaks)
                {
                    continue;
                }

                foreach (var reversed in (ReadOnlySpan<bool>)[false, true])
                {
                    for (var i = 0; i < Symbols; i++)
                    {
                        var t = strongest[f0 + (2 * i)][b];
                        symbols[i] = (byte)(reversed ? 15 - t : t);
                    }

                    var (code, agree) = Match(symbols);
                    if (code < 0 || agree < Symbols - MaxErrors)
                    {
                        continue;
                    }

                    // Of the overlapping hits on one tag (a frame or a bin either way), keep the cleanest, then the strongest.
                    var energy = 0.0;
                    for (var i = 0; i < Symbols; i++)
                    {
                        var tone = reversed ? 15 - symbols[i] : symbols[i];
                        energy += power[f0 + (2 * i)][b + (2 * tone)];
                    }

                    var s = (agree * 1e3) + Math.Log10(energy + 1e-30);
                    if (s > score)
                    {
                        score = s;
                        var (c, tag, signature) = Codes[code];
                        found = new RsIdTag(c, tag, signature, CentreOf(b), TimeSpan.FromSeconds((double)f0 * hop / rate), Symbols - agree, reversed);
                    }
                }
            }
        }

        return found;
    }

    /// <summary>The code whose codeword agrees with the most symbols, and how many (−1 if none of note).</summary>
    private static (int Code, int Agree) Match(byte[] symbols)
    {
        // A steady carrier or a two-tone FSK signal reads as one or two tones over and over: no tag does.
        var seen = 0;
        foreach (var s in symbols)
        {
            seen |= 1 << s;
        }

        if (System.Numerics.BitOperations.PopCount((uint)seen) < MinTones)
        {
            return (-1, 0);
        }

        var best = -1;
        var agree = 0;
        for (var k = 0; k < ByTriple.Length; k++)
        {
            var c = ByTriple[k][Triple(symbols, k)];
            if (c < 0 || c == best)
            {
                continue;
            }

            var word = Codewords[c];
            var same = 0;
            for (var i = 0; i < Symbols; i++)
            {
                same += word[i] == symbols[i] ? 1 : 0;
            }

            if (same > agree)
            {
                agree = same;
                best = c;
            }
        }

        return (best, agree);
    }

    /// <summary>Linear interpolation of interleaved I/Q to another rate (the input is filtered well inside both).</summary>
    private static float[] Resample(float[] iq, double from, double to)
    {
        var n = iq.Length / 2;
        var count = (int)Math.Floor((n - 1) * to / from);
        var output = new float[2 * Math.Max(0, count)];
        for (var j = 0; j < count; j++)
        {
            var pos = j * from / to;
            var i = (int)pos;
            var frac = (float)(pos - i);
            output[2 * j] = iq[2 * i] + (frac * (iq[2 * (i + 1)] - iq[2 * i]));
            output[(2 * j) + 1] = iq[(2 * i) + 1] + (frac * (iq[(2 * (i + 1)) + 1] - iq[(2 * i) + 1]));
        }

        return output;
    }
}
