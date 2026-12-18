namespace FlexDecoder.Modes.AcarsVhf;

/// <summary>
/// The plain-old ACARS air interface on VHF (ARINC 618, which is not public; this follows public
/// descriptions): AM, an MSK audio signal at 2400 bit/s using 1200 Hz and 2400 Hz, a pre-key of
/// ones, then the characters "+", "*", SYN, SYN, SOH and the block. Characters are 7-bit ASCII
/// with an odd parity bit, sent least significant bit first; the block check sequence
/// (CRC-16/KERMIT) is two octets without parity, then DEL.
/// </summary>
public static class AcarsVhfLink
{
    public const double BitRate = 2400;
    public const double LowToneHz = 1200;
    public const double HighToneHz = 2400;
    public const double CentreHz = (LowToneHz + HighToneHz) / 2;

    public const byte Soh = 0x01;
    public const byte Stx = 0x02;
    public const byte Etx = 0x03;
    public const byte Syn = 0x16;
    public const byte Etb = 0x17;
    public const byte Del = 0x7F;

    /// <summary>Header characters after SOH: mode, address (7), acknowledgement, label (2), block ID.</summary>
    public const int HeaderLength = 12;

    /// <summary>Longest text in one block, characters.</summary>
    public const int MaxText = 220;

    /// <summary><paramref name="c"/> (7 bits) with its odd parity bit as bit 7.</summary>
    public static byte WithParity(int c)
    {
        c &= 0x7F;
        return (byte)(System.Numerics.BitOperations.PopCount((uint)c) % 2 == 0 ? c | 0x80 : c);
    }

    /// <summary>The octet has odd parity over all eight bits.</summary>
    public static bool ParityOk(byte b) => System.Numerics.BitOperations.PopCount(b) % 2 == 1;

    /// <summary>CRC-16/KERMIT (reflected CCITT, initial 0): 0 over data followed by its CRC, low octet first.</summary>
    public static ushort Kermit(ReadOnlySpan<byte> b)
    {
        var crc = 0;
        foreach (var x in b)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
        }

        return (ushort)crc;
    }

    /// <summary>
    /// The octets of a block from mode through DEL, as the parser takes them: characters with
    /// parity, ETX (or ETB when more blocks follow), BCS, DEL.
    /// </summary>
    /// <param name="text">The text after STX (for a downlink, starting with the message number and flight); none for no STX.</param>
    public static byte[] Block(char mode, string registration, char ack, string label, char blockId, string? text, bool final = true)
    {
        var body = new List<byte> { WithParity(mode) };
        body.AddRange(registration.PadLeft(7, '.')[..7].Select(c => WithParity(c)));
        body.Add(WithParity(ack));
        body.AddRange(label.PadRight(2)[..2].Select(c => WithParity(c)));
        body.Add(WithParity(blockId));
        if (text is not null)
        {
            body.Add(WithParity(Stx));
            body.AddRange(text.Select(c => WithParity(c)));
        }

        body.Add(WithParity(final ? Etx : Etb));
        var crc = Kermit([.. body]);
        body.Add((byte)crc);
        body.Add((byte)(crc >> 8));
        body.Add(Del);
        return [.. body];
    }

    /// <summary>
    /// Every bit sent for a block (from <see cref="Block"/>): the pre-key, "+*", SYN SYN SOH, the
    /// block, and a few trailing ones while the transmitter keys off.
    /// </summary>
    public static bool[] Bits(ReadOnlySpan<byte> block, int preKeyBits = 128)
    {
        var bits = new List<bool>();
        for (var i = 0; i < preKeyBits; i++)
        {
            bits.Add(true);
        }

        void Octet(byte b)
        {
            for (var i = 0; i < 8; i++)
            {
                bits.Add(((b >> i) & 1) == 1);
            }
        }

        Octet(WithParity('+'));
        Octet(WithParity('*'));
        Octet(Syn);
        Octet(Syn);
        Octet(Soh);
        foreach (var b in block)
        {
            Octet(b);
        }

        for (var i = 0; i < 8; i++)
        {
            bits.Add(true);
        }

        return [.. bits];
    }
}

/// <summary>
/// How data bits map onto the two tones. Public descriptions disagree, so the receiver tries all
/// three and keeps the one under which the sync characters appear.
/// </summary>
public enum AcarsBitCoding
{
    /// <summary>2400 Hz: the bit is the same as the one before; 1200 Hz: it changed.</summary>
    Differential,

    /// <summary>1200 Hz: the same; 2400 Hz: changed.</summary>
    DifferentialInverted,

    /// <summary>2400 Hz is 1, 1200 Hz is 0 (or the other way round: the sync search takes either polarity).</summary>
    Direct,
}

/// <summary>What a ground station or aircraft sends, for tests and sweeps: bits → MSK audio → AM.</summary>
public static class AcarsVhfEncoder
{
    /// <summary>Whether each bit is sent on the 2400 Hz tone.</summary>
    public static bool[] Tones(IReadOnlyList<bool> bits, AcarsBitCoding coding = AcarsBitCoding.Differential)
    {
        var tones = new bool[bits.Count];
        var previous = true;
        for (var i = 0; i < bits.Count; i++)
        {
            tones[i] = coding switch
            {
                AcarsBitCoding.Differential => bits[i] == previous,
                AcarsBitCoding.DifferentialInverted => bits[i] != previous,
                _ => bits[i],
            };
            previous = bits[i];
        }

        return tones;
    }

    /// <summary>Continuous-phase MSK audio: half a cycle of 1200 Hz or a whole cycle of 2400 Hz per bit.</summary>
    /// <param name="clockError">Relative bit-clock error of the transmitter (1e-4 = 100 ppm fast).</param>
    public static float[] Audio(IReadOnlyList<bool> tones, double sampleRate, double clockError = 0, double phase = 0)
    {
        var samplesPerBit = sampleRate / (AcarsVhfLink.BitRate * (1 + clockError));
        var n = (int)Math.Ceiling(tones.Count * samplesPerBit);
        var audio = new float[n];
        for (var i = 0; i < n; i++)
        {
            var high = tones[Math.Min(tones.Count - 1, (int)(i / samplesPerBit))];
            phase += 2 * Math.PI * (high ? AcarsVhfLink.HighToneHz : AcarsVhfLink.LowToneHz) / sampleRate;
            audio[i] = (float)Math.Sin(phase);
        }

        return audio;
    }

    /// <summary>Audio amplitude-modulated onto a carrier at <paramref name="carrierHz"/>: interleaved I/Q, carrier amplitude 1.</summary>
    public static float[] Am(ReadOnlySpan<float> audio, double sampleRate, double depth = 0.6, double carrierHz = 0)
    {
        var iq = new float[audio.Length * 2];
        for (var i = 0; i < audio.Length; i++)
        {
            var a = 1 + (depth * audio[i]);
            var ph = 2 * Math.PI * carrierHz * i / sampleRate;
            iq[2 * i] = (float)(a * Math.Cos(ph));
            iq[(2 * i) + 1] = (float)(a * Math.Sin(ph));
        }

        return iq;
    }

    /// <summary>A whole block as AM I/Q.</summary>
    public static float[] Encode(ReadOnlySpan<byte> block, double sampleRate, AcarsBitCoding coding = AcarsBitCoding.Differential,
        double depth = 0.6, double carrierHz = 0, double clockError = 0, int preKeyBits = 128) =>
        Am(Audio(Tones(AcarsVhfLink.Bits(block, preKeyBits), coding), sampleRate, clockError), sampleRate, depth, carrierHz);
}
