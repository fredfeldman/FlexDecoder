namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// PACTOR-III constants, from H.-P. Helfert and T. Rink, "The PACTOR-III Protocol", technical
/// description, SCS GmbH &amp; Co. KG, 2004 (copy at http://ecjones.org/PT-III.pdf). That
/// description gives the tones, speed levels, modulation, cycle, packet headers and status byte,
/// but not the convolutional code's generator polynomials, the puncturing, the interleaver, the
/// control-signal codes or the compression tables, so the user data cannot be decoded.
/// </summary>
internal static class Pactor3Protocol
{
    /// <summary>Tone n is at 480 + 120·n Hz in the audio passband, n = 0…17.</summary>
    public const int Tones = 18;

    public const double FirstToneHz = 480;

    public const double ToneSpacingHz = 120;

    /// <summary>Centre of the whole signal in the audio passband; the channel frequency is this point.</summary>
    public const double CentreHz = 1500;

    /// <summary>The physical data rate is 100 Bd on every speed level.</summary>
    public const double SymbolRate = 100;

    /// <summary>ARQ cycle: short cycles 1.25 s, data mode 3.75 s (1.4 and 4.2 s in long-path mode).</summary>
    public const double ShortCycleSeconds = 1.25;

    public const double LongCycleSeconds = 3.75;

    public const double LongPathShortCycleSeconds = 1.4;

    public const double LongPathLongCycleSeconds = 4.2;

    /// <summary>The tones that carry the variable packet headers and the control signals.</summary>
    public const int HeaderToneA = 5;

    public const int HeaderToneB = 12;

    /// <summary>Tone frequency relative to the signal centre.</summary>
    public static double ToneOffsetHz(int tone) => FirstToneHz + (tone * ToneSpacingHz) - CentreHz;

    /// <summary>The tones each speed level uses (index 1…6; the table in section 2).</summary>
    public static IReadOnlyList<int[]> ToneSets { get; } =
    [
        [],
        [5, 12],
        [3, 5, 7, 10, 12, 14],
        [.. Enumerable.Range(2, 14)],
        [.. Enumerable.Range(2, 14)],
        [.. Enumerable.Range(1, 16)],
        [.. Enumerable.Range(0, 18)],
    ];

    /// <summary>Speed levels 1–3 are DBPSK, 4–6 DQPSK.</summary>
    public static bool IsDqpsk(int level) => level >= 4;

    /// <summary>Rate 1/2 on levels 1–4 (constraint length 9 on level 1, 7 above), 3/4 on 5, 8/9 on 6.</summary>
    public static string CodeRate(int level) => level switch { 5 => "3/4", 6 => "8/9", _ => "1/2" };

    /// <summary>Physical (raw) bit rate per speed level, bit/s.</summary>
    public static int PhysicalRate(int level) => level switch { 1 => 200, 2 => 600, 3 => 1400, 4 => 2800, 5 => 3200, _ => 3600 };

    /// <summary>Usable bytes per packet per speed level, short cycle.</summary>
    public static int ShortCycleBytes(int level) => level switch { 1 => 5, 2 => 23, 3 => 59, 4 => 122, 5 => 212, _ => 284 };

    /// <summary>Usable bytes per packet per speed level, long cycle.</summary>
    public static int LongCycleBytes(int level) => level switch { 1 => 36, 2 => 116, 3 => 276, 4 => 556, 5 => 956, _ => 1276 };

    /// <summary>
    /// The sixteen variable packet headers, sent on tones 5 and 12 (section 4). Every pair differs in
    /// exactly 16 of the 32 bits and every one has 16 ones, which also checks the transcription.
    /// </summary>
    public static IReadOnlyList<uint> VariableHeaders { get; } =
    [
        0x1873174f, 0xfc0f6047, 0x0a4c7ea7, 0x09bce11f,
        0x8e67c43c, 0x7268a47b, 0x842bba9b, 0x87db2523,
        0x4d55aa6a, 0xb15aca2d, 0x4719d4cd, 0x44e94b75,
        0x3ccd91a9, 0xc0c2f1ee, 0x3681ef0e, 0x357170b6,
    ];

    /// <summary>
    /// The constant packet headers on the other tones (section 4), as printed. CH7 and CH11 read
    /// the same there; which header goes on which tone is not stated.
    /// </summary>
    public static IReadOnlyList<ushort> ConstantHeaders { get; } =
    [
        0xc324, 0xf987, 0xb1c8, 0xf370,
        0x801d, 0x7c3d, 0xd8f1, 0x5a3c,
        0x792d, 0x8397, 0x33aa, 0x5a3c,
        0x823c, 0x073f, 0xf798, 0xd801,
    ];

    /// <summary>
    /// What a variable header says. The description names bit 0 (request: a repeated packet),
    /// bits 2 and 3 (speed level 1–4, modulo 4) and bit 4 (cycle: 0 short, 1 long) of a 4-bit
    /// value; here they are taken as bits 0, 1–2 and 3 of the header's index.
    /// </summary>
    public static (bool Request, int LevelModulo4, bool LongCycle) HeaderFields(int index) =>
        ((index & 1) != 0, (index >> 1) & 3, (index & 8) != 0);

    public static int HeaderIndex(bool request, int level, bool longCycle) =>
        (request ? 1 : 0) | ((level % 4) << 1) | (longCycle ? 8 : 0);
}
