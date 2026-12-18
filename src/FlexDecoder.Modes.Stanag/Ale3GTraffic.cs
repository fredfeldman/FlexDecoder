namespace FlexDecoder.Modes.Stanag;

/// <summary>
/// The 48-bit PDUs carried by BW1 (C.5.3.4, C.5.4.4.2–3): traffic management (TM) and the HDL
/// acknowledgement and end-of-message PDUs, told apart by their 3-bit protocol field.
/// </summary>
public static class Ale3GBw1
{
    public const int PayloadBits = 48;

    /// <summary>Reads a BW1 payload, or null if its CRC or check pattern fails.</summary>
    public static Ale3GPdu? Read(ReadOnlySpan<byte> bits)
    {
        if (bits.Length != PayloadBits)
        {
            return null;
        }

        var copy = bits.ToArray();
        long Field(int from, int length)
        {
            var v = 0L;
            for (var i = from; i < from + length; i++)
            {
                v = (v << 1) | copy[i];
            }

            return v;
        }

        switch (Field(0, 3))
        {
            case 0b001 when Ale3G.Crc(bits[..36], Ale3G.Crc12, 12) == Field(36, 12):
                return new Ale3GTm((int)Field(3, 2), (int)Field(5, 11), (int)Field(16, 11), (int)Field(27, 3), (int)Field(30, 6));
            case 0b000 when bits[3] == 0 && Field(28, 4) == 0 && Ale3G.Crc(bits[3..28], Ale3G.Crc16, 16) == Field(32, 16):
                return new Ale3GHdlAck((int)Field(4, 24));
            case 0b000 when bits[3] == 1 && System.Numerics.BitOperations.PopCount((ulong)(Field(4, 44) ^ Ale3GHdlEom.Check)) <= 4:
                return new Ale3GHdlEom();
            default:
                return null;
        }
    }

    internal static void Put(List<byte> bits, long value, int length)
    {
        for (var i = length - 1; i >= 0; i--)
        {
            bits.Add((byte)((value >> i) & 1));
        }
    }
}

/// <summary>A TM PDU (table C-XXXVI): request, confirm or terminate a traffic link.</summary>
public sealed record Ale3GTm(int Priority, int Destination, int Source, int Type, int Argument) : Ale3GPdu
{
    public static string TypeName(int type) => type switch { 0 => "request", 1 => "confirm", 2 => "terminate", _ => $"type {type}" };

    public static string PriorityName(int p) => p switch { 0 => "highest", 1 => "high", 2 => "routine", _ => "low" };

    /// <summary>Traffic types (table C-XXXVII, after C-XXXIV).</summary>
    public static string TrafficName(int code) => code switch
    {
        0 => "HDL, 24 packets",
        1 => "HDL, 12 packets",
        2 => "HDL, 6 packets",
        3 => "HDL, 3 packets",
        4 => "LDL, 512 bytes",
        5 => "LDL, 256 bytes",
        6 => "LDL, 128 bytes",
        7 => "LDL, 64 bytes",
        8 => "ANDVT",
        9 => "digital voice",
        10 => "analog voice",
        11 => "MIL-STD-188-110 serial",
        12 => "high quality 9600",
        13 => "high quality 6400",
        14 => "high quality 4800",
        15 => "high quality 3200",
        16 => "STANAG 4285",
        61 => "packet",
        62 => "circuit",
        63 => "no traffic",
        _ => $"traffic type {code}",
    };

    /// <summary>TM_TERM reasons (table C-XXXVII).</summary>
    public static string ReasonName(int code) => code switch
    {
        0 => "abort",
        1 => "relink",
        2 => "sign off",
        3 => "unlink",
        4 => "unlink acknowledged",
        5 => "unlink, not all received",
        6 => "suspend",
        _ => $"reason {code}",
    };

    public override byte[] Bits()
    {
        var bits = new List<byte>();
        Ale3GBw1.Put(bits, 0b001, 3);
        Ale3GBw1.Put(bits, Priority, 2);
        Ale3GBw1.Put(bits, Destination, 11);
        Ale3GBw1.Put(bits, Source, 11);
        Ale3GBw1.Put(bits, Type, 3);
        Ale3GBw1.Put(bits, Argument, 6);
        Ale3GBw1.Put(bits, Ale3G.Crc([.. bits], Ale3G.Crc12, 12), 12);
        return [.. bits];
    }
}

/// <summary>HDL_ACK (table C-XLVII): one bit per packet of the last HDL data transmission, first packet first (1 = received).</summary>
public sealed record Ale3GHdlAck(int Mask) : Ale3GPdu
{
    /// <summary>Packets acknowledged.</summary>
    public int Acknowledged => System.Numerics.BitOperations.PopCount((uint)Mask);

    public override byte[] Bits()
    {
        var bits = new List<byte>();
        Ale3GBw1.Put(bits, 0b000, 3);
        Ale3GBw1.Put(bits, 0, 1);
        Ale3GBw1.Put(bits, Mask, 24);
        Ale3GBw1.Put(bits, 0, 4);
        Ale3GBw1.Put(bits, Ale3G.Crc(bits.ToArray().AsSpan(3, 25), Ale3G.Crc16, 16), 16);
        return [.. bits];
    }
}

/// <summary>HDL_EOM (table C-XLVIII): the sender has every packet acknowledged.</summary>
public sealed record Ale3GHdlEom : Ale3GPdu
{
    /// <summary>The 44-bit check pattern A5A5A5A5A5A.</summary>
    public const long Check = 0xA5A5A5A5A5A;

    public override byte[] Bits()
    {
        var bits = new List<byte>();
        Ale3GBw1.Put(bits, 0b000, 3);
        Ale3GBw1.Put(bits, 1, 1);
        Ale3GBw1.Put(bits, Check, 44);
        return [.. bits];
    }
}

/// <summary>
/// An LDL data packet (BW3, tables C-LV and C-LVI): n payload bytes, a 17-bit sequence number
/// (bit 16 end of message, bit 15 start, then the byte count or packets to go) and 8 control bits.
/// </summary>
public sealed record Ale3GLdlData(byte[] Payload, int Sequence, int Control) : Ale3GPdu
{
    public bool EndOfMessage => (Sequence & 0x10000) != 0;

    public bool StartOfMessage => (Sequence & 0x8000) != 0;

    /// <summary>Bytes of datagram data in the payload (the rest is fill).</summary>
    public int DataBytes => EndOfMessage ? Math.Min(Sequence & 0x3FF, Payload.Length) : Payload.Length;

    /// <summary>Where the packet stands in its datagram.</summary>
    public string Position => (EndOfMessage, StartOfMessage) switch
    {
        (true, true) => "only packet",
        (true, false) => "last packet",
        (false, true) => $"first of {(Sequence & 0x3FF) + 1} packets",
        _ => $"{Sequence & 0x3FF} packet(s) to follow",
    };

    /// <summary>The 8n+25 packet bits (before the CRC).</summary>
    public override byte[] Bits()
    {
        var bits = new List<byte>();
        foreach (var b in Payload)
        {
            Ale3GBw1.Put(bits, b, 8);
        }

        Ale3GBw1.Put(bits, Sequence, 17);
        Ale3GBw1.Put(bits, Control, 8);
        return [.. bits];
    }

    /// <summary>Reads a packet of <paramref name="n"/> bytes from its bits and CRC, or null if the CRC fails.</summary>
    public static Ale3GLdlData? Read(ReadOnlySpan<byte> bits, int n)
    {
        var length = (8 * n) + 25;
        if (bits.Length < length + 32)
        {
            return null;
        }

        var crc = 0L;
        for (var i = 0; i < 32; i++)
        {
            crc = (crc << 1) | bits[length + i];
        }

        if (Ale3G.Crc(bits[..length], Ale3G.Crc32, 32) != crc)
        {
            return null;
        }

        var payload = new byte[n];
        for (var i = 0; i < 8 * n; i++)
        {
            payload[i / 8] = (byte)((payload[i / 8] << 1) | bits[i]);
        }

        var sequence = 0;
        var control = 0;
        for (var i = 0; i < 25; i++)
        {
            if (i < 17)
            {
                sequence = (sequence << 1) | bits[(8 * n) + i];
            }
            else
            {
                control = (control << 1) | bits[(8 * n) + i];
            }
        }

        return new Ale3GLdlData(payload, sequence, control);
    }
}

/// <summary>
/// A BW4 burst's two bits (C.5.5.4.2–3): from the receiver an LDL_ACK (ack bit, then datagram
/// complete), from the sender an LDL_EOM (always 1, 1). Which way it went is not on the air.
/// </summary>
public sealed record Ale3GLdlAck(bool Ack, bool Complete) : Ale3GPdu
{
    public override byte[] Bits() => [(byte)(Ack ? 1 : 0), (byte)(Complete ? 1 : 0)];
}

/// <summary>A BW3 burst whose packet was not decoded: larger than 64 bytes, or received with errors.</summary>
public sealed record Ale3GLdlUndecoded : Ale3GPdu
{
    public override byte[] Bits() => [];
}
