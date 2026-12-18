namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// Reads or writes a run of bits MSB first, so that one description of a syntax table serves
/// both the parser and the encoder.
/// </summary>
public sealed class BitCursor
{
    private readonly List<byte> _bits;

    private BitCursor(List<byte> bits, bool writing)
    {
        _bits = bits;
        Writing = writing;
    }

    public bool Writing { get; }

    /// <summary>Bits read or written so far.</summary>
    public int Position { get; private set; }

    /// <summary>True when a read ran past the end.</summary>
    public bool Overrun { get; private set; }

    public int Length => _bits.Count;

    public static BitCursor Reader(IReadOnlyList<byte> bits) => new([.. bits], false);

    public static BitCursor Writer() => new([], true);

    public byte[] ToArray() => [.. _bits];

    /// <summary>An unsigned field of up to 32 bits.</summary>
    public void U(ref int value, int bits)
    {
        long v = value;
        UL(ref v, bits);
        value = (int)v;
    }

    public void U(ref bool value)
    {
        int v = value ? 1 : 0;
        U(ref v, 1);
        value = v != 0;
    }

    public void UL(ref long value, int bits)
    {
        if (Writing)
        {
            for (int i = bits - 1; i >= 0; i--)
                _bits.Add((byte)((value >> i) & 1));
            Position += bits;
            return;
        }

        long v = 0;
        for (int i = 0; i < bits; i++)
        {
            int b = 0;
            if (Position < _bits.Count)
                b = _bits[Position];
            else
                Overrun = true;
            Position++;
            v = (v << 1) | (long)b;
        }
        value = v;
    }

    /// <summary>Skips (or writes zeros for) <paramref name="bits"/> bits.</summary>
    public void Skip(int bits)
    {
        long zero = 0;
        while (bits > 0)
        {
            int n = Math.Min(bits, 32);
            UL(ref zero, n);
            zero = 0;
            bits -= n;
        }
    }
}

/// <summary>The CRC-32 of A/322 §6.1.2.2: x^32+x^21+x^16+x^11+1, register preset to ones, MSB first.</summary>
public static class L1Crc
{
    public static uint Compute(IReadOnlyList<byte> bits, int count)
    {
        uint crc = 0xFFFFFFFF;
        for (int i = 0; i < count; i++)
        {
            uint feedback = (uint)(bits[i] & 1) ^ (crc >> 31);
            crc <<= 1;
            if (feedback != 0)
                crc ^= 0x00210801;
        }
        return crc;
    }

    /// <summary>True when the last 32 of <paramref name="length"/> bits are the CRC of the rest.</summary>
    public static bool Check(IReadOnlyList<byte> bits, int length)
    {
        if (length < 32 || bits.Count < length)
            return false;
        uint crc = Compute(bits, length - 32);
        uint sent = 0;
        for (int i = length - 32; i < length; i++)
            sent = (sent << 1) | bits[i];
        return crc == sent;
    }

    /// <summary>Overwrites the last 32 of <paramref name="bits"/> with the CRC of the rest.</summary>
    public static void Append(byte[] bits)
    {
        uint crc = Compute(bits, bits.Length - 32);
        for (int i = 0; i < 32; i++)
            bits[bits.Length - 32 + i] = (byte)((crc >> (31 - i)) & 1);
    }
}

/// <summary>Names for L1 signalling values (A/322 §9.2, §9.3).</summary>
public static class L1Names
{
    public static readonly int[] GuardIntervalSamples = [0, 192, 384, 512, 768, 1024, 1536, 2048, 2432, 3072, 3648, 4096, 4864];

    public static int? FftSize(int value) => value switch { 0 => 8192, 1 => 16384, 2 => 32768, _ => null };

    public static string Fft(int value) => FftSize(value) is int n ? $"{n / 1024}K" : $"reserved ({value})";

    public static string GuardInterval(int value) =>
        value is >= 1 and <= 12 ? $"GI{value}_{GuardIntervalSamples[value]}" : $"reserved ({value})";

    /// <summary>Table 9.14: (Dx, Dy) for the SISO scattered pilot patterns.</summary>
    public static (int Dx, int Dy)? PilotPattern(int value) =>
        value is >= 0 and < 16 ? (new[] { 3, 4, 6, 8, 12, 16, 24, 32 }[value / 2], value % 2 == 0 ? 2 : 4) : null;

    public static string Pilot(int value) => PilotPattern(value) is { } p ? $"SP{p.Dx}_{p.Dy}" : $"reserved ({value})";

    public static string Modulation(int value) => value switch
    {
        0 => "QPSK", 1 => "16QAM-NUC", 2 => "64QAM-NUC", 3 => "256QAM-NUC", 4 => "1024QAM-NUC", 5 => "4096QAM-NUC",
        _ => $"reserved ({value})",
    };

    public static string CodeRate(int value) => value is >= 0 and <= 11 ? $"{value + 2}/15" : $"reserved ({value})";

    public static string FecType(int value) => value switch
    {
        0 => "BCH + 16K LDPC", 1 => "BCH + 64K LDPC", 2 => "CRC + 16K LDPC", 3 => "CRC + 64K LDPC",
        4 => "16K LDPC", 5 => "64K LDPC", _ => $"reserved ({value})",
    };

    public static string TimeInterleaver(int value) => value switch
    {
        0 => "none", 1 => "convolutional", 2 => "hybrid", _ => "reserved",
    };

    public static string Miso(int value) => value switch
    {
        0 => "no MISO", 1 => "MISO, 64 coefficients", 2 => "MISO, 256 coefficients", _ => "reserved",
    };

    public static string Papr(int value) => value switch
    {
        0 => "none", 1 => "tone reservation", 2 => "ACE", _ => "tone reservation and ACE",
    };

    public static string TimeInfo(int value) => value switch
    {
        0 => "not sent", 1 => "to the millisecond", 2 => "to the microsecond", _ => "to the nanosecond",
    };
}

/// <summary>L1-Basic (A/322 §9.2, Table 9.2): 200 bits in the first preamble symbol, protected by its own CRC.</summary>
public sealed class L1Basic
{
    public const int Bits = 200;

    public int Version = 1;
    public int MimoScatteredPilotEncoding;
    public bool LlsFlag;
    public int TimeInfoFlag;
    public bool ReturnChannelFlag;
    public int PaprReduction;
    public int FrameLengthMode;
    public int FrameLength;
    public int ExcessSamplesPerSymbol;
    public int TimeOffset;
    public int AdditionalSamples;
    public int NumSubframes;
    public int PreambleNumSymbols;
    public int PreambleReducedCarriers;
    public int L1DetailContentTag;
    public int L1DetailSizeBytes;
    public int L1DetailFecType;
    public int L1DetailAdditionalParityMode;
    public int L1DetailTotalCells;
    public bool FirstSubMimo;
    public int FirstSubMiso;
    public int FirstSubFftSize;
    public int FirstSubReducedCarriers;
    public int FirstSubGuardInterval;
    public int FirstSubNumOfdmSymbols;
    public int FirstSubScatteredPilotPattern;
    public int FirstSubScatteredPilotBoost;
    public bool FirstSubSbsFirst;
    public bool FirstSubSbsLast;
    public bool FirstSubMimoMixed;
    public long Reserved = (1L << 47) - 1;

    private void Sync(BitCursor c)
    {
        c.U(ref Version, 3);
        c.U(ref MimoScatteredPilotEncoding, 1);
        c.U(ref LlsFlag);
        c.U(ref TimeInfoFlag, 2);
        c.U(ref ReturnChannelFlag);
        c.U(ref PaprReduction, 2);
        c.U(ref FrameLengthMode, 1);
        if (FrameLengthMode == 0)
        {
            c.U(ref FrameLength, 10);
            c.U(ref ExcessSamplesPerSymbol, 13);
        }
        else
        {
            c.U(ref TimeOffset, 16);
            c.U(ref AdditionalSamples, 7);
        }
        c.U(ref NumSubframes, 8);
        c.U(ref PreambleNumSymbols, 3);
        c.U(ref PreambleReducedCarriers, 3);
        c.U(ref L1DetailContentTag, 2);
        c.U(ref L1DetailSizeBytes, 13);
        c.U(ref L1DetailFecType, 3);
        c.U(ref L1DetailAdditionalParityMode, 2);
        c.U(ref L1DetailTotalCells, 19);
        c.U(ref FirstSubMimo);
        c.U(ref FirstSubMiso, 2);
        c.U(ref FirstSubFftSize, 2);
        c.U(ref FirstSubReducedCarriers, 3);
        c.U(ref FirstSubGuardInterval, 4);
        c.U(ref FirstSubNumOfdmSymbols, 11);
        c.U(ref FirstSubScatteredPilotPattern, 5);
        c.U(ref FirstSubScatteredPilotBoost, 3);
        c.U(ref FirstSubSbsFirst);
        c.U(ref FirstSubSbsLast);
        c.U(ref FirstSubMimoMixed);
        c.UL(ref Reserved, 47);
    }

    /// <summary>The 200 bits, CRC included.</summary>
    public byte[] ToBits()
    {
        var c = BitCursor.Writer();
        Sync(c);
        c.Skip(32);
        var bits = c.ToArray();
        L1Crc.Append(bits);
        return bits;
    }

    /// <summary>Reads 200 bits; null when the CRC is wrong.</summary>
    public static L1Basic? Parse(IReadOnlyList<byte> bits)
    {
        if (bits.Count < Bits || !L1Crc.Check(bits, Bits))
            return null;
        var l1 = new L1Basic();
        l1.Sync(BitCursor.Reader(bits));
        return l1;
    }

    /// <summary>L1-Detail FEC mode 1–7, or null for the reserved value.</summary>
    public int? DetailMode => L1DetailFecType <= 6 ? L1DetailFecType + 1 : null;

    public int PreambleSymbols => PreambleNumSymbols + 1;

    public int Subframes => NumSubframes + 1;

    public override bool Equals(object? obj) => obj is L1Basic o && o.ToBits().SequenceEqual(ToBits());

    public override int GetHashCode() => 0;
}

/// <summary>One PLP in L1-Detail (A/322 §9.3.4–9.3.9).</summary>
public sealed class L1DetailPlp
{
    public int Id;
    public bool LlsFlag;
    public int Layer;
    public int Start;
    public int Size;
    public int ScramblerType;
    public int FecType;
    public int Mod = -1;
    public int Cod = -1;
    public int TiMode;
    public int FecBlockStart;
    public int CtiFecBlockStart;
    public int NumChannelBonded;
    public int ChannelBondingFormat;
    public List<int> BondedRfIds = [];
    public bool MimoStreamCombining;
    public bool MimoIqInterleaving;
    public bool MimoPh;
    public int Type;
    public int NumSubslices;
    public int SubsliceInterval;
    public bool TiExtendedInterleaving;
    public int CtiDepth;
    public int CtiStartRow;
    public bool HtiInterSubframe;
    public int HtiNumTiBlocks;
    public int HtiNumFecBlocksMax;
    public List<int> HtiNumFecBlocks = [0];
    public bool HtiCellInterleaver;
    public int LdmInjectionLevel;
    public bool Mimo;

    public string Describe()
    {
        var parts = new List<string>();
        if (FecType <= 5)
            parts.Add($"{L1Names.Modulation(Mod)} {L1Names.CodeRate(Cod)} {L1Names.FecType(FecType)}");
        else
            parts.Add(L1Names.FecType(FecType));
        parts.Add(Layer == 0 ? "core layer" : $"enhanced layer {Layer} (LDM injection {LdmInjectionLevel})");
        parts.Add($"cells {Start}+{Size}");
        parts.Add($"time interleaver {L1Names.TimeInterleaver(TiMode)}");
        if (Layer == 0 && Type == 1)
            parts.Add($"{NumSubslices + 1} subslices every {SubsliceInterval} cells");
        if (NumChannelBonded > 0)
            parts.Add($"bonded over {NumChannelBonded + 1} RF channels");
        if (LlsFlag)
            parts.Add("carries LLS");
        if (ScramblerType != 0)
            parts.Add($"scrambler type {ScramblerType}");
        return string.Join(", ", parts);
    }
}

/// <summary>One subframe in L1-Detail (A/322 §9.3.3).</summary>
public sealed class L1DetailSubframe
{
    public bool Mimo;
    public int Miso;
    public int FftSize;
    public int ReducedCarriers;
    public int GuardInterval;
    public int NumOfdmSymbols;
    public int ScatteredPilotPattern;
    public int ScatteredPilotBoost;
    public bool SbsFirst;
    public bool SbsLast;
    public bool SubframeMultiplex;
    public bool FrequencyInterleaver;
    public int SbsNullCells;
    public bool MimoMixed;
    public List<L1DetailPlp> Plps = [];

    public string Describe() =>
        $"{L1Names.Fft(FftSize)} {L1Names.GuardInterval(GuardInterval)} {L1Names.Pilot(ScatteredPilotPattern)}"
        + $" boost {ScatteredPilotBoost}, {NumOfdmSymbols + 1} symbols"
        + (ReducedCarriers != 0 ? $", carriers reduced by {ReducedCarriers}" : "")
        + (FrequencyInterleaver ? ", frequency interleaved" : "")
        + (Miso != 0 ? ", " + L1Names.Miso(Miso) : "")
        + (Mimo ? ", MIMO" : "");
}

/// <summary>L1-Detail (A/322 §9.3, Table 9.9): the frame's subframes and PLPs, in a variable number of bytes.</summary>
public sealed class L1Detail
{
    public int Version = 2;
    public int NumRf;
    public List<int> BondedBsids = [];
    public long TimeSec;
    public int TimeMsec;
    public int TimeUsec;
    public int TimeNsec;
    public List<L1DetailSubframe> Subframes = [];
    public int Bsid;

    /// <summary>Bits of L1D_reserved found when parsing.</summary>
    public int ReservedBits { get; private set; }

    private void Sync(BitCursor c, L1Basic basic)
    {
        c.U(ref Version, 4);
        c.U(ref NumRf, 3);
        while (!c.Writing && BondedBsids.Count < NumRf)
            BondedBsids.Add(0);
        for (int r = 0; r < NumRf; r++)
        {
            int bsid = BondedBsids[r];
            c.U(ref bsid, 16);
            BondedBsids[r] = bsid;
            c.Skip(3);
        }
        if (basic.TimeInfoFlag != 0)
        {
            c.UL(ref TimeSec, 32);
            c.U(ref TimeMsec, 10);
            if (basic.TimeInfoFlag != 1)
            {
                c.U(ref TimeUsec, 10);
                if (basic.TimeInfoFlag != 2)
                    c.U(ref TimeNsec, 10);
            }
        }

        if (!c.Writing)
            Subframes = Enumerable.Range(0, basic.Subframes).Select(_ => new L1DetailSubframe()).ToList();
        for (int i = 0; i < basic.Subframes; i++)
        {
            var s = Subframes[i];
            if (i > 0)
            {
                c.U(ref s.Mimo);
                c.U(ref s.Miso, 2);
                c.U(ref s.FftSize, 2);
                c.U(ref s.ReducedCarriers, 3);
                c.U(ref s.GuardInterval, 4);
                c.U(ref s.NumOfdmSymbols, 11);
                c.U(ref s.ScatteredPilotPattern, 5);
                c.U(ref s.ScatteredPilotBoost, 3);
                c.U(ref s.SbsFirst);
                c.U(ref s.SbsLast);
            }
            else if (!c.Writing)
            {
                s.Mimo = basic.FirstSubMimo;
                s.Miso = basic.FirstSubMiso;
                s.FftSize = basic.FirstSubFftSize;
                s.ReducedCarriers = basic.FirstSubReducedCarriers;
                s.GuardInterval = basic.FirstSubGuardInterval;
                s.NumOfdmSymbols = basic.FirstSubNumOfdmSymbols;
                s.ScatteredPilotPattern = basic.FirstSubScatteredPilotPattern;
                s.ScatteredPilotBoost = basic.FirstSubScatteredPilotBoost;
                s.SbsFirst = basic.FirstSubSbsFirst;
                s.SbsLast = basic.FirstSubSbsLast;
                s.MimoMixed = basic.FirstSubMimoMixed;
            }
            if (basic.NumSubframes > 0)
                c.U(ref s.SubframeMultiplex);
            c.U(ref s.FrequencyInterleaver);
            if (i == 0 ? basic.FirstSubSbsFirst || basic.FirstSubSbsLast : s.SbsFirst || s.SbsLast)
                c.U(ref s.SbsNullCells, 13);
            int numPlp = s.Plps.Count - 1;
            c.U(ref numPlp, 6);
            if (!c.Writing)
                s.Plps = Enumerable.Range(0, numPlp + 1).Select(_ => new L1DetailPlp()).ToList();
            bool mimo = i == 0 ? basic.FirstSubMimo : s.Mimo;
            foreach (var p in s.Plps)
            {
                c.U(ref p.Id, 6);
                c.U(ref p.LlsFlag);
                c.U(ref p.Layer, 2);
                c.U(ref p.Start, 24);
                c.U(ref p.Size, 24);
                c.U(ref p.ScramblerType, 2);
                c.U(ref p.FecType, 4);
                if (p.FecType <= 5)
                {
                    c.U(ref p.Mod, 4);
                    c.U(ref p.Cod, 4);
                }
                c.U(ref p.TiMode, 2);
                if (p.TiMode == 0)
                    c.U(ref p.FecBlockStart, 15);
                else if (p.TiMode == 1)
                    c.U(ref p.CtiFecBlockStart, 22);
                if (NumRf > 0)
                {
                    c.U(ref p.NumChannelBonded, 3);
                    if (p.NumChannelBonded > 0)
                    {
                        c.U(ref p.ChannelBondingFormat, 2);
                        while (!c.Writing && p.BondedRfIds.Count < p.NumChannelBonded + 1)
                            p.BondedRfIds.Add(0);
                        for (int k = 0; k <= p.NumChannelBonded; k++)
                        {
                            int id = p.BondedRfIds[k];
                            c.U(ref id, 3);
                            p.BondedRfIds[k] = id;
                        }
                    }
                }
                if (mimo)
                {
                    c.U(ref p.MimoStreamCombining);
                    c.U(ref p.MimoIqInterleaving);
                    c.U(ref p.MimoPh);
                }
                if (p.Layer == 0)
                {
                    c.U(ref p.Type, 1);
                    if (p.Type == 1)
                    {
                        c.U(ref p.NumSubslices, 14);
                        c.U(ref p.SubsliceInterval, 24);
                    }
                    if ((p.TiMode == 1 || p.TiMode == 2) && p.Mod == 0)
                        c.U(ref p.TiExtendedInterleaving);
                    if (p.TiMode == 1)
                    {
                        c.U(ref p.CtiDepth, 3);
                        c.U(ref p.CtiStartRow, 11);
                    }
                    else if (p.TiMode == 2)
                    {
                        c.U(ref p.HtiInterSubframe);
                        c.U(ref p.HtiNumTiBlocks, 4);
                        c.U(ref p.HtiNumFecBlocksMax, 12);
                        int count = p.HtiInterSubframe ? p.HtiNumTiBlocks + 1 : 1;
                        while (!c.Writing && p.HtiNumFecBlocks.Count < count)
                            p.HtiNumFecBlocks.Add(0);
                        for (int k = 0; k < count; k++)
                        {
                            int n = p.HtiNumFecBlocks[k];
                            c.U(ref n, 12);
                            p.HtiNumFecBlocks[k] = n;
                        }
                        c.U(ref p.HtiCellInterleaver);
                    }
                }
                else
                {
                    c.U(ref p.LdmInjectionLevel, 5);
                }
            }
        }

        c.U(ref Bsid, 16);
        if (Version >= 2)
        {
            for (int i = 0; i < basic.Subframes; i++)
            {
                var s = Subframes[i];
                if (i > 0)
                    c.U(ref s.MimoMixed);
                if (i == 0 ? basic.FirstSubMimoMixed : s.MimoMixed)
                {
                    foreach (var p in s.Plps)
                    {
                        c.U(ref p.Mimo);
                        if (p.Mimo)
                        {
                            c.U(ref p.MimoStreamCombining);
                            c.U(ref p.MimoIqInterleaving);
                            c.U(ref p.MimoPh);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// The L1-Detail bits, padded with reserved zeros to a whole number of bytes and ending in the
    /// CRC. Sets <see cref="L1Basic.L1DetailSizeBytes"/> to match.
    /// </summary>
    public byte[] ToBits(L1Basic basic)
    {
        var c = BitCursor.Writer();
        Sync(c, basic);
        int bytes = (c.Length + 32 + 7) / 8;
        c.Skip(bytes * 8 - c.Length);
        var bits = c.ToArray();
        L1Crc.Append(bits);
        basic.L1DetailSizeBytes = bytes;
        return bits;
    }

    /// <summary>Reads L1-Detail as L1-Basic describes it; null when the CRC is wrong or the fields overrun.</summary>
    public static L1Detail? Parse(IReadOnlyList<byte> bits, L1Basic basic)
    {
        int length = basic.L1DetailSizeBytes * 8;
        if (length < 32 || bits.Count < length || !L1Crc.Check(bits, length))
            return null;
        var detail = new L1Detail();
        var c = BitCursor.Reader(bits.Take(length - 32).ToList());
        detail.Sync(c, basic);
        if (c.Overrun)
            return null;
        detail.ReservedBits = length - 32 - c.Position;
        return detail;
    }
}
