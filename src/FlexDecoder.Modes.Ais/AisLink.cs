namespace FlexDecoder.Modes.Ais;

/// <summary>
/// The AIS VHF data link as ITU-R M.1371-5 Annex 2 describes it: 9600 bit/s GMSK (BT 0.4 on
/// transmit, modulation index 0.5, so ±2400 Hz), NRZI (a 0 is a change of level), and an HDLC
/// packet: a 24-bit training sequence of alternating 0s and 1s, the start flag, the data
/// bit-stuffed, a 16-bit FCS (the HDLC CRC, ISO/IEC 13239), the end flag. Data octets go out
/// least-significant bit first as HDLC sends them, while the message tables number bits from
/// the most significant: so the message's bits are reversed in each octet on the air.
/// </summary>
public static class AisLink
{
    public const double BitRate = 9600;

    /// <summary>Peak deviation for modulation index 0.5 at 9600 bit/s.</summary>
    public const double DeviationHz = 2400;

    /// <summary>Gaussian filter bandwidth-time product on transmit.</summary>
    public const double TransmitBt = 0.4;

    /// <summary>Channel 87B (AIS 1, "A").</summary>
    public const double ChannelAHz = 161_975_000;

    /// <summary>Channel 88B (AIS 2, "B").</summary>
    public const double ChannelBHz = 162_025_000;

    /// <summary>Shortest message (types 7, 10, 13 with one address): 72 bits.</summary>
    public const int MinMessageBits = 72;

    /// <summary>Longest message: five slots, 1008 bits.</summary>
    public const int MaxMessageBits = 1008;

    /// <summary>The training sequence's length, bits.</summary>
    public const int TrainingBits = 24;

    /// <summary>The bit-level HDLC FCS register after data and FCS have passed through it: the "good" residue.</summary>
    public const ushort GoodResidue = 0xF0B8;

    /// <summary>One bit into the HDLC CRC register (CRC-16/X-25, reflected, polynomial 0x8408).</summary>
    public static ushort CrcStep(ushort crc, bool bit)
    {
        var x = (crc ^ (bit ? 1 : 0)) & 1;
        crc >>= 1;
        return x != 0 ? (ushort)(crc ^ 0x8408) : crc;
    }

    /// <summary>"A" or "B" for the two AIS channels, as NMEA writes them; otherwise empty.</summary>
    public static string ChannelName(double frequencyHz) =>
        Math.Abs(frequencyHz - ChannelAHz) < 5_000 ? "A"
        : Math.Abs(frequencyHz - ChannelBHz) < 5_000 ? "B"
        : "";

    /// <summary>The bits to send for one message, before NRZI: training, flag, stuffed data and FCS, flag.</summary>
    /// <param name="message">The message, its bits most-significant first in each octet (as the tables number them).</param>
    public static List<bool> Packet(ReadOnlySpan<byte> message, int bufferBits = 8)
    {
        var bits = new List<bool>((message.Length * 10) + 80);
        for (var i = 0; i < TrainingBits; i++)
        {
            bits.Add((i & 1) == 1);
        }

        AddFlag(bits);

        // On the air each octet goes least-significant bit first, i.e. the message's bit 7 of the
        // octet (its last) first. The FCS covers the bits in the order they are sent.
        var data = new List<bool>((message.Length * 8) + 16);
        foreach (var octet in message)
        {
            for (var k = 0; k < 8; k++)
            {
                data.Add(((octet >> k) & 1) != 0);
            }
        }

        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc = CrcStep(crc, b);
        }

        var fcs = (ushort)~crc;
        for (var k = 0; k < 16; k++)
        {
            data.Add(((fcs >> k) & 1) != 0);
        }

        var ones = 0;
        foreach (var b in data)
        {
            bits.Add(b);
            ones = b ? ones + 1 : 0;
            if (ones == 5)
            {
                bits.Add(false);
                ones = 0;
            }
        }

        AddFlag(bits);
        for (var i = 0; i < bufferBits; i++)
        {
            bits.Add(i % 2 == 0);
        }

        return bits;
    }

    /// <summary>NRZI: a 0 changes the level, a 1 keeps it. Returns levels, true = +deviation.</summary>
    public static bool[] Nrzi(IReadOnlyList<bool> bits, bool level = true)
    {
        var line = new bool[bits.Count];
        for (var i = 0; i < bits.Count; i++)
        {
            if (!bits[i])
            {
                level = !level;
            }

            line[i] = level;
        }

        return line;
    }

    private static void AddFlag(List<bool> bits)
    {
        bits.Add(false);
        for (var i = 0; i < 6; i++)
        {
            bits.Add(true);
        }

        bits.Add(false);
    }
}

/// <summary>A message whose FCS checked.</summary>
/// <param name="Message">The message, bits most-significant first in each octet.</param>
/// <param name="StartSample">Sample at which the start flag ended.</param>
/// <param name="EndSample">Sample at which the end flag ended.</param>
public sealed record AisPacket(byte[] Message, long StartSample, long EndSample)
{
    public int BitLength => Message.Length * 8;
}

/// <summary>
/// Undoes <see cref="AisLink.Packet"/> on received bits (after NRZI decoding): finds flags,
/// drops stuffed zeros, discards aborts (seven 1s), keeps whole-octet packets of 72–1008 data
/// bits whose FCS checks.
/// </summary>
public sealed class AisDeframer
{
    private const int MaxBits = AisLink.MaxMessageBits + 16;

    private readonly List<bool> _bits = new(MaxBits + 8);
    private bool _inFrame;
    private int _ones;
    private long _frameStart;

    /// <summary>A flag has been seen and data is being collected.</summary>
    public bool InFrame => _inFrame;

    /// <summary>Packets that ended on a flag with a plausible length but failed the FCS.</summary>
    public long BadFrames { get; private set; }

    public AisPacket? Add(bool bit, long sample)
    {
        if (bit)
        {
            _ones++;
            if (_ones >= 7)
            {
                _inFrame = false;
                _bits.Clear();
                return null;
            }

            if (_inFrame)
            {
                _bits.Add(true);
                if (_bits.Count > MaxBits + 8)
                {
                    _inFrame = false;
                    _bits.Clear();
                }
            }

            return null;
        }

        var ones = _ones;
        _ones = 0;
        if (ones == 6)
        {
            return OnFlag(sample);
        }

        if (ones == 5)
        {
            return null; // stuffed zero
        }

        if (_inFrame)
        {
            _bits.Add(false);
        }

        return null;
    }

    private AisPacket? OnFlag(long sample)
    {
        // The flag's leading 0 and six 1s went into the frame: take them back out.
        var flagBits = Math.Min(7, _bits.Count);
        _bits.RemoveRange(_bits.Count - flagBits, flagBits);

        AisPacket? packet = null;
        var n = _bits.Count;
        if (_inFrame && n >= AisLink.MinMessageBits + 16 && n <= MaxBits && n % 8 == 0)
        {
            ushort crc = 0xFFFF;
            foreach (var b in _bits)
            {
                crc = AisLink.CrcStep(crc, b);
            }

            if (crc == AisLink.GoodResidue)
            {
                var message = new byte[(n - 16) / 8];
                for (var i = 0; i < n - 16; i++)
                {
                    if (_bits[i])
                    {
                        message[i >> 3] |= (byte)(1 << (i & 7));
                    }
                }

                packet = new AisPacket(message, _frameStart, sample);
            }
            else
            {
                BadFrames++;
            }
        }

        _bits.Clear();
        _inFrame = true;
        _frameStart = sample;
        return packet;
    }

    public void Reset()
    {
        _bits.Clear();
        _inFrame = false;
        _ones = 0;
    }
}
