using System.Buffers.Binary;
using System.Net;

namespace FlexDecoder.Signal.OpenHpsdr;

/// <summary>
/// OpenHPSDR Protocol 2 (the "new protocol" of current ANAN firmware), receive side only, as
/// Thetis and piHPSDR speak it. Each kind of packet has its own port, counted from the radio's
/// port 1024: general (+0), receiver-specific (+1) and high-priority (+3) to the radio;
/// high-priority status (+1) and DDC n's I/Q (+11 + n) from it. Frequencies are phase words of
/// the 122.88 MHz clock; integers are big-endian.
/// </summary>
public static class OpenHpsdrProtocol2
{
    public const int GeneralOffset = 0;
    public const int ReceiverSpecificOffset = 1;
    public const int HighPriorityOffset = 3;
    public const int StatusFromOffset = 1;
    public const int FirstDdcFromOffset = 11;

    public const int GeneralLength = 60;
    public const int ControlLength = 1444;
    public const int IqHeaderLength = 16;

    /// <summary>The rates each DDC can run at (the firmware takes the rate in kHz).</summary>
    public static IReadOnlyList<int> SampleRates { get; } = [48_000, 96_000, 192_000, 384_000, 768_000, 1_536_000];

    public static byte[] DiscoveryRequest()
    {
        var packet = new byte[60];
        packet[4] = 0x02;
        return packet;
    }

    /// <summary>Reads a Protocol 2 discovery reply (sequence 0, status 2 idle or 3 in use), or null.</summary>
    public static OpenHpsdrRadioInfo? ParseDiscoveryReply(ReadOnlySpan<byte> reply, IPEndPoint from)
    {
        if (reply.Length < 21 || reply.Length > 128 || reply[0] != 0 || reply[1] != 0 || reply[2] != 0 || reply[3] != 0 || reply[4] is not (0x02 or 0x03))
        {
            return null;
        }

        if (reply[5..11].IndexOfAnyExcept((byte)0) < 0)
        {
            // All-zero MAC: a discovery request (ours, looped back), not a reply.
            return null;
        }

        var mac = string.Join(":", reply[5..11].ToArray().Select(b => b.ToString("X2")));
        return new OpenHpsdrRadioInfo(from, mac, reply[11], reply[13], reply[4] == 0x03, Protocol: 2, DdcCount: reply[20]);
    }

    /// <summary>A frequency as the phase word of the 122.88 MHz clock: Hz × 2³² / 122.88 MHz.</summary>
    public static uint PhaseWord(double hz) => (uint)Math.Clamp(Math.Round(hz * 4294967296.0 / 122.88e6), 0, uint.MaxValue);

    /// <summary>The general packet: phase words, not hertz; the hardware timer on; no PA, no Alex.</summary>
    public static byte[] General(uint sequence)
    {
        var packet = new byte[GeneralLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet, sequence);
        packet[37] = 0x08;
        packet[38] = 0x01;
        return packet;
    }

    /// <summary>
    /// The receiver-specific packet: <paramref name="receivers"/> DDCs from <paramref name="firstDdc"/>
    /// on, each on ADC 0 at <paramref name="sampleRate"/> with 24-bit samples.
    /// </summary>
    public static byte[] ReceiverSpecific(uint sequence, int adcCount, int firstDdc, int receivers, int sampleRate)
    {
        var packet = new byte[ControlLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet, sequence);
        packet[4] = (byte)adcCount;
        for (var r = 0; r < receivers; r++)
        {
            var ddc = firstDdc + r;
            packet[7] |= (byte)(1 << ddc);
            var block = 17 + (6 * ddc);
            packet[block] = 0;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(block + 1), (ushort)(sampleRate / 1000));
            packet[block + 5] = 24;
        }

        return packet;
    }

    /// <summary>
    /// The high-priority packet: the run bit (MOX never set), each receiver's DDC frequency, the
    /// transmit frequency kept on the first receiver, and the step attenuator of ADC 0 (ADC 1, unused, at 31 dB).
    /// </summary>
    public static byte[] HighPriority(uint sequence, bool run, int firstDdc, IReadOnlyList<double> frequencies, int attenuationDb)
    {
        var packet = new byte[ControlLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet, sequence);
        packet[4] = run ? (byte)0x01 : (byte)0x00;
        for (var r = 0; r < frequencies.Count; r++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(9 + (4 * (firstDdc + r))), PhaseWord(frequencies[r]));
        }

        if (frequencies.Count > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(329), PhaseWord(frequencies[0]));
        }

        packet[1442] = 0x1F;
        packet[1443] = (byte)Math.Clamp(attenuationDb, 0, 31);
        return packet;
    }

    /// <summary>
    /// Unpacks a DDC I/Q packet (sequence, timestamp, bits per sample, samples per frame, then
    /// 24-bit big-endian I and Q) into interleaved floats. Returns the pairs written, or 0 when it is not one.
    /// </summary>
    public static int UnpackIq(ReadOnlySpan<byte> packet, Span<float> output, out uint sequence)
    {
        sequence = 0;
        if (packet.Length < IqHeaderLength)
        {
            return 0;
        }

        sequence = BinaryPrimitives.ReadUInt32BigEndian(packet);
        // Bytes 12–13 give the bits per sample; the DDCs are asked for 24, and clients do not check it.
        var count = BinaryPrimitives.ReadUInt16BigEndian(packet[14..]);
        count = (ushort)Math.Min(count, Math.Min((packet.Length - IqHeaderLength) / 6, output.Length / 2));
        var samples = packet[IqHeaderLength..];
        for (var k = 0; k < count; k++)
        {
            var p = 6 * k;
            output[2 * k] = Int24(samples[p..]) * (1f / 8388608f);
            output[(2 * k) + 1] = Int24(samples[(p + 3)..]) * (1f / 8388608f);
        }

        return count;
    }

    /// <summary>Whether a high-priority status packet flags an ADC 0 overload (byte 5, bit 0).</summary>
    public static bool StatusOverload(ReadOnlySpan<byte> packet) => packet.Length > 5 && (packet[5] & 0x01) != 0;

    private static int Int24(ReadOnlySpan<byte> b) => ((sbyte)b[0] << 16) | (b[1] << 8) | b[2];
}
