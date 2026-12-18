namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// PACTOR-I frame constants and the parts of the protocol a listener needs.
/// </summary>
/// <remarks>
/// Sources (all public):
/// <list type="bullet">
/// <item>E. C. Jones, AE4TM, and H.-P. Helfert, DL6MAA (SCS), "PACTOR – Short system description",
/// http://ecjones.org/pactor.html: 1.25 s cycle, 0.96 s packets of 192 (96) bits at 200 (100) Bd,
/// 12-bit control signals of 10 ms bits, 0.29 s CS receive gap; header for sync, memory ARQ and
/// listen mode, inverted with every new packet; shift polarity toggled every cycle; 16-bit CRC on
/// x^16+x^12+x^5+1 over the whole packet except the header; CS1 4D5, CS2 AB2, CS3 34B, CS4 D2C
/// (hex, LSB right); listen mode finds packets by CRC match; FEC packets repeated without the gap;
/// QRT packets carry the QRT bit and the receiving station's address byte-reversed.</item>
/// <item>ARRL, "PACTOR" by S. L. Karty, N5SK, https://www.arrl.org/pactor: header 55 hex; the
/// first data packet has header AA hex and packet count 1; addresses up to eight characters,
/// unused places filled with 0F hex; data 64 (160) bits at 100 (200) Bd; Huffman table.</item>
/// <item>ARRL HF Digital Handbook as reproduced at https://cercis.org/electronics/transmission-modes.crcs
/// (tables 9.2–9.5): status bits 0–1 packet count, 2–3 data format (00 8-bit ASCII, 01 Huffman),
/// 6 break-in, 7 QRT; RS (1E hex) is the idle character in both formats; characters are never
/// split across packets; the call packet is header (1 byte, 100 Bd), called address (8 bytes,
/// 100 Bd), called address again (6 bytes, 200 Bd).</item>
/// </list>
/// Not published in any of these, and so assumed (and stated where shown): bytes go out least
/// significant bit first, as the Huffman codes do; addresses are ASCII; the CRC's start value,
/// final inversion, bit order and byte order (<see cref="PactorCrc"/> tries every combination).
/// </remarks>
public static class PactorProtocol
{
    public const double CycleSeconds = 1.25;
    public const double PacketSeconds = 0.96;
    public const double ControlSignalSeconds = 0.12;

    /// <summary>Control signals are always 12 bits at 100 Bd.</summary>
    public const int ControlSignalBits = 12;

    /// <summary>Header of a packet; inverted (AA) in every packet carrying new information.</summary>
    public const byte Header = 0x55;

    /// <summary>Filler after a callsign in an address field.</summary>
    public const byte AddressFill = 0x0F;

    public const int AddressBytes = 8;

    /// <summary>The call packet's 200 Bd copy of the address is this long.</summary>
    public const int FastAddressBytes = 6;

    /// <summary>Data bytes in a packet at <paramref name="baud"/> (100 or 200).</summary>
    public static int DataBytes(int baud) => baud == 200 ? 20 : 8;

    /// <summary>Bits in a packet at <paramref name="baud"/>: header, data, status, CRC.</summary>
    public static int PacketBits(int baud) => 8 * (1 + DataBytes(baud) + 1 + 2);

    /// <summary>The four control signals as published (hex, least significant bit on the right).</summary>
    public static readonly IReadOnlyList<int> ControlSignals = [0x4D5, 0xAB2, 0x34B, 0xD2C];

    /// <summary>Bits of <paramref name="value"/>, least significant first (the assumed order on air).</summary>
    public static IEnumerable<bool> BitsLsbFirst(int value, int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return ((value >> i) & 1) != 0;
        }
    }

    /// <summary>Bytes to bits, each byte least significant bit first.</summary>
    public static IEnumerable<bool> BitsLsbFirst(IEnumerable<byte> bytes) => bytes.SelectMany(b => BitsLsbFirst(b, 8));

    /// <summary>Packs bits (least significant first in each byte) into bytes.</summary>
    public static byte[] ToBytes(ReadOnlySpan<bool> bits)
    {
        var bytes = new byte[bits.Length / 8];
        for (var i = 0; i < bytes.Length * 8; i++)
        {
            if (bits[i])
            {
                bytes[i / 8] |= (byte)(1 << (i % 8));
            }
        }

        return bytes;
    }
}

/// <summary>What a packet's data field holds (status bits 2–3).</summary>
public enum PactorDataFormat
{
    Ascii = 0,
    Huffman = 1,
    Undefined2 = 2,
    Undefined3 = 3,
}

/// <summary>The status byte: packet count, data format, break-in and QRT requests.</summary>
public readonly record struct PactorStatus(int Count, PactorDataFormat Format, bool BreakIn, bool Qrt, int Spare)
{
    public static PactorStatus FromByte(byte b) =>
        new(b & 3, (PactorDataFormat)((b >> 2) & 3), (b & 0x40) != 0, (b & 0x80) != 0, (b >> 4) & 3);

    public byte ToByte() => (byte)((Count & 3) | ((int)Format << 2) | (Spare << 4) | (BreakIn ? 0x40 : 0) | (Qrt ? 0x80 : 0));

    /// <summary>A status a real station sends: a defined format, undefined bits clear.</summary>
    public bool Plausible => Spare == 0 && Format is PactorDataFormat.Ascii or PactorDataFormat.Huffman;
}

/// <summary>
/// One way of computing and placing the CCITT CRC (x^16+x^12+x^5+1). The sources name the
/// polynomial only; start value, final inversion, bit order and which CRC byte goes first are not
/// published, so a listener tries all sixteen combinations and keeps the one that matches.
/// </summary>
/// <param name="Init">Register start value.</param>
/// <param name="Reflected">Bits fed least significant first (as sent), with the reversed polynomial 8408.</param>
/// <param name="XorOut">Inverted at the end (FFFF) or not (0).</param>
/// <param name="LowByteFirst">The CRC's low byte is sent first.</param>
public readonly record struct PactorCrc(ushort Init, bool Reflected, ushort XorOut, bool LowByteFirst)
{
    /// <summary>The combination the encoder uses (the HDLC / X.25 convention for a serial line sent LSB first); an assumption.</summary>
    public static PactorCrc Default { get; } = new(0xFFFF, true, 0xFFFF, true);

    /// <summary>Every combination, the default first.</summary>
    public static IReadOnlyList<PactorCrc> All { get; } = BuildAll();

    private static readonly ushort[] ReflectedTable = Table(true);
    private static readonly ushort[] NormalTable = Table(false);

    public ushort Compute(ReadOnlySpan<byte> data)
    {
        var crc = Init;
        if (Reflected)
        {
            foreach (var b in data)
            {
                crc = (ushort)((crc >> 8) ^ ReflectedTable[(crc ^ b) & 0xFF]);
            }
        }
        else
        {
            foreach (var b in data)
            {
                crc = (ushort)((crc << 8) ^ NormalTable[((crc >> 8) ^ b) & 0xFF]);
            }
        }

        return (ushort)(crc ^ XorOut);
    }

    /// <summary>The two CRC bytes in the order sent.</summary>
    public (byte First, byte Second) Bytes(ReadOnlySpan<byte> data)
    {
        var crc = Compute(data);
        return LowByteFirst ? ((byte)crc, (byte)(crc >> 8)) : ((byte)(crc >> 8), (byte)crc);
    }

    /// <summary>Whether the last two bytes of <paramref name="frame"/> are this CRC of the rest.</summary>
    public bool Check(ReadOnlySpan<byte> frame)
    {
        var (a, b) = Bytes(frame[..^2]);
        return frame[^2] == a && frame[^1] == b;
    }

    public override string ToString() =>
        $"CRC-16 CCITT, start {Init:X4}, {(Reflected ? "LSB first" : "MSB first")}, {(XorOut != 0 ? "inverted" : "not inverted")}, {(LowByteFirst ? "low byte first" : "high byte first")}";

    private static List<PactorCrc> BuildAll()
    {
        var all = new List<PactorCrc> { Default };
        foreach (var init in new ushort[] { 0xFFFF, 0x0000 })
        {
            foreach (var reflected in new[] { true, false })
            {
                foreach (var xor in new ushort[] { 0xFFFF, 0x0000 })
                {
                    foreach (var low in new[] { true, false })
                    {
                        var v = new PactorCrc(init, reflected, xor, low);
                        if (v != Default)
                        {
                            all.Add(v);
                        }
                    }
                }
            }
        }

        return all;
    }

    private static ushort[] Table(bool reflected)
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            int crc;
            if (reflected)
            {
                crc = i;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
                }
            }
            else
            {
                crc = i << 8;
                for (var k = 0; k < 8; k++)
                {
                    crc = (crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1;
                }
            }

            table[i] = (ushort)crc;
        }

        return table;
    }
}
