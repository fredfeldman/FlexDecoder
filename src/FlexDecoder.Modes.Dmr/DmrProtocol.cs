namespace FlexDecoder.Modes.Dmr;

/// <summary>Which of the SYNC patterns of ETSI TS 102 361-1 table 9.2 a burst carried.</summary>
public enum DmrSyncKind
{
    None,
    BsVoice,
    BsData,
    MsVoice,
    MsData,
    Ts1Voice,
    Ts1Data,
    Ts2Voice,
    Ts2Data,
}

/// <summary>The Data Type of a general data burst's slot type (table 9.22).</summary>
public enum DmrDataType
{
    PiHeader = 0,
    VoiceLcHeader = 1,
    TerminatorWithLc = 2,
    Csbk = 3,
    MbcHeader = 4,
    MbcContinuation = 5,
    DataHeader = 6,
    Rate12Data = 7,
    Rate34Data = 8,
    Idle = 9,
    Rate1Data = 10,
    Usbd = 11,
}

/// <summary>Constants and burst layout of ETSI TS 102 361-1.</summary>
public static class Dmr
{
    public const double SymbolRate = 4800;

    /// <summary>Deviation of the ±3 symbols (clause 10.2.2.1); ±1 is a third of it.</summary>
    public const double OuterDeviationHz = 1944;

    /// <summary>Roll-off of the square root raised cosine filter (clause 10.2.2.2: flat to 1 920 Hz, zero from 2 880 Hz).</summary>
    public const double RollOff = 0.2;

    /// <summary>Symbols in a burst (264 bits), not counting the CACH.</summary>
    public const int BurstSymbols = 132;

    /// <summary>Symbols in a CACH (24 bits).</summary>
    public const int CachSymbols = 12;

    /// <summary>One TDMA slot: 30 ms.</summary>
    public const int SlotSymbols = 144;

    /// <summary>Index in the burst of the first symbol of the centre field (SYNC or EMB + embedded signalling).</summary>
    public const int CentreFirstSymbol = 54;

    public const int CentreSymbols = 24;

    /// <summary>The 48-bit patterns of table 9.2, in hex.</summary>
    public static readonly IReadOnlyDictionary<DmrSyncKind, string> SyncHex = new Dictionary<DmrSyncKind, string>
    {
        [DmrSyncKind.BsVoice] = "755FD7DF75F7",
        [DmrSyncKind.BsData] = "DFF57D75DF5D",
        [DmrSyncKind.MsVoice] = "7F7D5DD57DFD",
        [DmrSyncKind.MsData] = "D5D7F77FD757",
        [DmrSyncKind.Ts1Voice] = "5D577F7757FF",
        [DmrSyncKind.Ts1Data] = "F7FDD5DDFD55",
        [DmrSyncKind.Ts2Voice] = "7DFFD5F55D5F",
        [DmrSyncKind.Ts2Data] = "D7557F5FF7F5",
    };

    /// <summary>Symbol (+3, +1, −1, −3) of a dibit (bit 1, bit 0), table 10.3.</summary>
    public static int SymbolOf(int dibit) => dibit switch
    {
        1 => 3,
        0 => 1,
        2 => -1,
        _ => -3,
    };

    public static int DibitOf(int symbol) => symbol switch
    {
        3 => 1,
        1 => 0,
        -1 => 2,
        _ => 3,
    };

    /// <summary>The 24 symbols of a SYNC pattern.</summary>
    public static int[] SyncSymbols(DmrSyncKind kind)
    {
        var bits = DmrBits.FromHex(SyncHex[kind]);
        var s = new int[24];
        for (var i = 0; i < 24; i++)
        {
            s[i] = SymbolOf((bits[2 * i] << 1) | bits[(2 * i) + 1]);
        }

        return s;
    }

    public static bool IsVoice(DmrSyncKind k) => k is DmrSyncKind.BsVoice or DmrSyncKind.MsVoice or DmrSyncKind.Ts1Voice or DmrSyncKind.Ts2Voice;

    public static bool IsData(DmrSyncKind k) => k is DmrSyncKind.BsData or DmrSyncKind.MsData or DmrSyncKind.Ts1Data or DmrSyncKind.Ts2Data;

    public static bool IsBs(DmrSyncKind k) => k is DmrSyncKind.BsVoice or DmrSyncKind.BsData;

    /// <summary>Slot a TDMA direct mode SYNC names, else null.</summary>
    public static int? DirectSlot(DmrSyncKind k) => k switch
    {
        DmrSyncKind.Ts1Voice or DmrSyncKind.Ts1Data => 1,
        DmrSyncKind.Ts2Voice or DmrSyncKind.Ts2Data => 2,
        _ => null,
    };

    public static string DataTypeName(DmrDataType t) => t switch
    {
        DmrDataType.PiHeader => "PI header",
        DmrDataType.VoiceLcHeader => "Voice LC header",
        DmrDataType.TerminatorWithLc => "Terminator with LC",
        DmrDataType.Csbk => "CSBK",
        DmrDataType.MbcHeader => "MBC header",
        DmrDataType.MbcContinuation => "MBC continuation",
        DmrDataType.DataHeader => "Data header",
        DmrDataType.Rate12Data => "Rate 1/2 data",
        DmrDataType.Rate34Data => "Rate 3/4 data",
        DmrDataType.Idle => "Idle",
        DmrDataType.Rate1Data => "Rate 1 data",
        DmrDataType.Usbd => "Unified single block data",
        _ => "Reserved",
    };

    /// <summary>The 196 info bits of a general data burst (264 burst bits) in transmitted order.</summary>
    public static byte[] InfoBits(ReadOnlySpan<byte> burst264)
    {
        var info = new byte[196];
        burst264[..98].CopyTo(info);
        burst264.Slice(166, 98).CopyTo(info.AsSpan(98));
        return info;
    }

    /// <summary>The 20 slot type bits of a general data burst.</summary>
    public static int SlotTypeWord(ReadOnlySpan<byte> burst264) =>
        (DmrBits.Value(burst264.Slice(98, 10)) << 10) | DmrBits.Value(burst264.Slice(156, 10));

    /// <summary>EMB word (16 bits) of a voice burst with embedded signalling.</summary>
    public static int EmbWord(ReadOnlySpan<byte> burst264) =>
        (DmrBits.Value(burst264.Slice(108, 8)) << 8) | DmrBits.Value(burst264.Slice(148, 8));

    /// <summary>The 32 embedded signalling bits of a voice burst.</summary>
    public static ReadOnlySpan<byte> EmbeddedBits(ReadOnlySpan<byte> burst264) => burst264.Slice(116, 32);

    /// <summary>Formats a 24-bit DMR address.</summary>
    public static string Address(int id) => id switch
    {
        // TS 102 361-4 table A.8.
        0xFFFFFF => "16777215 (all call, every site)",
        0xFFFFFE => "16777214 (all call, some sites)",
        0xFFFFFD => "16777213 (all call, this site)",
        _ => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
