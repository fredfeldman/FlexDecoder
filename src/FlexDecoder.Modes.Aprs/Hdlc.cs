namespace FlexDecoder.Modes.Aprs;

/// <summary>
/// HDLC framing as AX.25 uses it (AX.25 2.2 §3.1, §3.6, §3.8): flags 01111110 around each
/// frame, a 0 inserted after every five 1s inside it, octets sent least-significant bit first
/// (the FCS too, low octet first, which puts its bit 15 last).
/// </summary>
public static class HdlcEncoder
{
    public const byte Flag = 0x7E;

    /// <summary>The bits to send, before NRZI: preamble flags, the frame and its FCS bit-stuffed, closing flags.</summary>
    /// <param name="frameWithFcs">Address field to FCS inclusive.</param>
    public static List<bool> Encode(ReadOnlySpan<byte> frameWithFcs, int preambleFlags, int closingFlags = 2)
    {
        var bits = new List<bool>(((frameWithFcs.Length + preambleFlags + closingFlags) * 8 * 6 / 5) + 8);
        for (var i = 0; i < preambleFlags; i++)
        {
            AddOctet(bits, Flag);
        }

        var ones = 0;
        foreach (var octet in frameWithFcs)
        {
            for (var k = 0; k < 8; k++)
            {
                var bit = ((octet >> k) & 1) != 0;
                bits.Add(bit);
                ones = bit ? ones + 1 : 0;
                if (ones == 5)
                {
                    bits.Add(false);
                    ones = 0;
                }
            }
        }

        for (var i = 0; i < Math.Max(1, closingFlags); i++)
        {
            AddOctet(bits, Flag);
        }

        return bits;
    }

    /// <summary>
    /// NRZI as HDLC uses it: a 0 is sent as a change of tone, a 1 as no change (Wikipedia,
    /// "Non-return-to-zero": HDLC uses "change-on-zero"). Returns the line levels, mark = true,
    /// starting from <paramref name="level"/>.
    /// </summary>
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

    private static void AddOctet(List<bool> bits, byte octet)
    {
        for (var k = 0; k < 8; k++)
        {
            bits.Add(((octet >> k) & 1) != 0);
        }
    }
}

/// <summary>A frame cut out between flags whose FCS checked.</summary>
/// <param name="Octets">Address field to information field (FCS removed).</param>
/// <param name="StartSample">Sample at which the opening flag ended.</param>
/// <param name="EndSample">Sample at which the closing flag ended.</param>
public sealed record HdlcFrame(byte[] Octets, long StartSample, long EndSample);

/// <summary>
/// Undoes <see cref="HdlcEncoder"/> on received bits (after NRZI decoding): finds flags,
/// drops stuffed zeros, discards aborts (seven or more 1s), keeps whole-octet frames of a
/// sensible length whose FCS checks.
/// </summary>
public sealed class HdlcDecoder
{
    /// <summary>Address (14) + control (1) + FCS (2): a frame shorter than this is not AX.25 (AX.25 2.2 §3.9).</summary>
    public const int MinOctets = 17;

    /// <summary>Ten addresses, control, PID, a 256-octet information field and FCS, with some room.</summary>
    public const int MaxOctets = 340;

    private readonly List<bool> _bits = new(MaxOctets * 8);
    private bool _inFrame;
    private int _ones;
    private long _frameStart;

    /// <summary>Consecutive flags with nothing between them, up to the latest flag: a preamble when several.</summary>
    public int FlagRun { get; private set; }

    /// <summary>Collecting a frame (a flag was seen and no abort since).</summary>
    public bool InFrame => _inFrame && _bits.Count > 0;

    /// <summary>Frames that ended on a flag after a preamble of at least two flags but failed the FCS.</summary>
    public long BadFrames { get; private set; }

    /// <summary>Adds one received bit; returns a frame when this bit completed one that checked.</summary>
    public HdlcFrame? Add(bool bit, long sample)
    {
        if (bit)
        {
            _ones++;
            if (_ones >= 7)
            {
                // Abort, or the idle line (all 1s): drop the frame and hunt for the next flag.
                _inFrame = false;
                _bits.Clear();
                FlagRun = 0;
                return null;
            }

            if (_inFrame)
            {
                _bits.Add(true);
                if (_bits.Count > MaxOctets * 8)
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

    private HdlcFrame? OnFlag(long sample)
    {
        // The flag's leading 0 and six 1s went into the frame: take them back out.
        var flagBits = Math.Min(7, _bits.Count);
        _bits.RemoveRange(_bits.Count - flagBits, flagBits);

        HdlcFrame? frame = null;
        var preamble = FlagRun;
        if (!_inFrame || _bits.Count == 0)
        {
            FlagRun++;
        }
        else
        {
            FlagRun = 1;
            if (_bits.Count % 8 == 0 && _bits.Count / 8 >= MinOctets)
            {
                var octets = new byte[_bits.Count / 8];
                for (var i = 0; i < _bits.Count; i++)
                {
                    if (_bits[i])
                    {
                        octets[i >> 3] |= (byte)(1 << (i & 7));
                    }
                }

                if (Ax25Fcs.Check(octets))
                {
                    frame = new HdlcFrame(octets[..^2], _frameStart, sample);
                }
                else if (preamble >= 2)
                {
                    BadFrames++;
                }
            }
        }

        _bits.Clear();
        _inFrame = true;
        _frameStart = sample;
        return frame;
    }

    public void Reset()
    {
        _bits.Clear();
        _inFrame = false;
        _ones = 0;
        FlagRun = 0;
    }
}
