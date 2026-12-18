using System.Buffers.Binary;
using System.Net;

namespace FlexDecoder.Signal.OpenHpsdr;

/// <summary>A failure talking to an OpenHPSDR radio.</summary>
public sealed class OpenHpsdrException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An OpenHPSDR radio as its discovery reply describes it.</summary>
/// <param name="Address">Where it answered from (its port 1024).</param>
/// <param name="Mac">Its MAC address, "00:1C:C0:A2:13:DD".</param>
/// <param name="BoardId">The board code (0 Metis/Atlas, 1 Hermes, 2 Griffin/Hermes II, 4 Angelia, 5 Orion, 6 Hermes-Lite, 10 Orion MkII).</param>
/// <param name="CodeVersion">Firmware (gateware) version.</param>
/// <param name="Busy">Already streaming to another program.</param>
/// <param name="ReportedReceivers">Receivers the gateware says it has (Hermes-Lite 2 only), else null.</param>
/// <param name="Protocol">1 or 2: which protocol the firmware speaks.</param>
/// <param name="DdcCount">Protocol 2: the DDCs the firmware reports, else 0.</param>
public sealed record OpenHpsdrRadioInfo(IPEndPoint Address, string Mac, int BoardId, int CodeVersion, bool Busy, int? ReportedReceivers = null,
    int Protocol = 1, int DdcCount = 0)
{
    public bool IsHermesLite => BoardId == 6;

    /// <summary>Hermes-Lite 2 gateware reports version 40 and up; the first Hermes-Lite less.</summary>
    public bool IsHermesLite2 => IsHermesLite && CodeVersion >= 40;

    public string BoardName => (BoardId, Protocol) switch
    {
        (0, 2) => "Atlas",
        (0, _) => "Metis",
        (1, _) => "Hermes",
        (2, 2) => "Hermes II (ANAN-10E/100B)",
        (2, _) => "Griffin",
        (4, _) => "ANAN Angelia",
        (5, _) => "ANAN Orion",
        (6, _) => IsHermesLite2 ? "Hermes-Lite 2" : "Hermes-Lite",
        (10, _) => "ANAN Orion MkII",
        _ => $"OpenHPSDR board {BoardId}",
    };

    /// <summary>
    /// Protocol 2: the first DDC a receiver uses. Angelia, Orion and Orion MkII keep DDC 0 and 1 for
    /// PureSignal feedback and receive on DDC 2 onwards, as Thetis and piHPSDR do.
    /// </summary>
    public int FirstDdc => Protocol == 2 && BoardId is 4 or 5 or 10 ? 2 : 0;

    /// <summary>How many receivers one stream may ask for: what the firmware reports, at most 4.</summary>
    public int MaxReceivers => Protocol == 2
        ? Math.Clamp(DdcCount > FirstDdc ? DdcCount - FirstDdc : OpenHpsdrProtocol.MaxReceivers, 1, OpenHpsdrProtocol.MaxReceivers)
        : Math.Clamp(ReportedReceivers ?? OpenHpsdrProtocol.MaxReceivers, 1, OpenHpsdrProtocol.MaxReceivers);

    /// <summary>Sample rates this protocol offers each receiver.</summary>
    public IReadOnlyList<int> SampleRates => Protocol == 2 ? OpenHpsdrProtocol2.SampleRates : OpenHpsdrProtocol.SampleRates;

    /// <summary>The top of the tuning range: the Hermes-Lite's ADC runs at 76.8 MHz, the others at 122.88 MHz.</summary>
    public double MaxFrequencyHz => IsHermesLite ? 38.4e6 : Protocol == 2 ? 61.44e6 : 55e6;

    public string Description =>
        $"{BoardName} at {Address.Address} (Protocol {Protocol}, firmware {CodeVersion / 10.0:0.0}{(Busy ? ", in use" : "")})";
}

/// <summary>
/// OpenHPSDR Protocol 1 ("Metis" protocol, as the Hermes-Lite 2, Hermes and ANAN radios speak it
/// over UDP port 1024): discovery, start and stop, and the 1032-byte data packets each way. Each
/// packet carries two 512-byte frames: a 7F 7F 7F sync, five control bytes (C0–C4) and 504 bytes
/// of samples.
/// </summary>
public static class OpenHpsdrProtocol
{
    public const int Port = 1024;
    public const int PacketLength = 1032;
    public const int FrameLength = 512;
    public const int SampleBytesPerFrame = 504;

    /// <summary>Protocol 1 allows more, but four receivers at 384 kHz already fill the link of a Hermes-Lite 2.</summary>
    public const int MaxReceivers = 4;

    /// <summary>The transmit side runs at 48 kHz whatever the receive rate: 63 samples per frame, 126 per packet.</summary>
    public const int TxSamplesPerPacket = 126;

    public static IReadOnlyList<int> SampleRates { get; } = [48_000, 96_000, 192_000, 384_000];

    /// <summary>C0 addresses (the control register number shifted left once; bit 0 is MOX and always 0 here).</summary>
    public const byte AddressConfig = 0x00;
    public const byte AddressTxFrequency = 0x02;
    public const byte AddressRx1Frequency = 0x04;
    public const byte AddressAttenuator = 0x14;

    public static byte[] DiscoveryRequest()
    {
        var packet = new byte[63];
        packet[0] = 0xEF;
        packet[1] = 0xFE;
        packet[2] = 0x02;
        return packet;
    }

    /// <summary>The start (or, with <paramref name="start"/> false, stop) command: I/Q only, no bandscope.</summary>
    public static byte[] StartStop(bool start)
    {
        var packet = new byte[64];
        packet[0] = 0xEF;
        packet[1] = 0xFE;
        packet[2] = 0x04;
        packet[3] = start ? (byte)0x01 : (byte)0x00;
        return packet;
    }

    /// <summary>Reads a Protocol 1 or Protocol 2 discovery reply, or returns null when <paramref name="reply"/> is neither.</summary>
    public static OpenHpsdrRadioInfo? ParseDiscoveryReply(ReadOnlySpan<byte> reply, IPEndPoint from)
    {
        if (OpenHpsdrProtocol2.ParseDiscoveryReply(reply, from) is { } p2)
        {
            return p2;
        }

        if (reply.Length < 11 || reply[0] != 0xEF || reply[1] != 0xFE || reply[2] is not (0x02 or 0x03))
        {
            return null;
        }

        var mac = string.Join(":", reply[3..9].ToArray().Select(b => b.ToString("X2")));
        int? receivers = null;
        if (reply[10] == 6 && reply.Length > 0x13 && reply[0x13] is > 0 and <= 32)
        {
            receivers = reply[0x13];
        }

        return new OpenHpsdrRadioInfo(from, mac, reply[10], reply[9], reply[2] == 0x03, receivers);
    }

    public static int SpeedBits(int sampleRate) => sampleRate switch
    {
        48_000 => 0,
        96_000 => 1,
        192_000 => 2,
        384_000 => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(sampleRate), $"OpenHPSDR radios run at 48, 96, 192 or 384 kHz, not {sampleRate / 1e3:0.###} kHz."),
    };

    /// <summary>I/Q samples per frame with <paramref name="receivers"/> receivers: each takes 6 bytes (24-bit I, Q), plus 2 bytes of microphone.</summary>
    public static int SamplesPerFrame(int receivers) => SampleBytesPerFrame / ((6 * receivers) + 2);

    /// <summary>Writes a host-to-radio packet: two frames with the given control bytes and silent transmit audio.</summary>
    public static void WriteHostPacket(Span<byte> packet, uint sequence, ReadOnlySpan<byte> control1, ReadOnlySpan<byte> control2)
    {
        packet[..PacketLength].Clear();
        packet[0] = 0xEF;
        packet[1] = 0xFE;
        packet[2] = 0x01;
        packet[3] = 0x02;
        BinaryPrimitives.WriteUInt32BigEndian(packet[4..], sequence);
        WriteFrame(packet.Slice(8, FrameLength), control1);
        WriteFrame(packet.Slice(8 + FrameLength, FrameLength), control2);
    }

    private static void WriteFrame(Span<byte> frame, ReadOnlySpan<byte> control)
    {
        frame[0] = frame[1] = frame[2] = 0x7F;
        control[..5].CopyTo(frame[3..]);
    }

    /// <summary>Whether <paramref name="packet"/> is radio-to-host I/Q (endpoint 6); gives its sequence number.</summary>
    public static bool IsIqPacket(ReadOnlySpan<byte> packet, out uint sequence)
    {
        sequence = 0;
        if (packet.Length < PacketLength || packet[0] != 0xEF || packet[1] != 0xFE || packet[2] != 0x01 || packet[3] != 0x06)
        {
            return false;
        }

        sequence = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        return true;
    }

    /// <summary>
    /// Unpacks the I/Q of an I/Q packet: receiver r's interleaved I, Q floats (±1.0 full scale) go
    /// to <paramref name="output"/>[r], which needs room for 2 × 2 × <see cref="SamplesPerFrame"/>.
    /// Returns the pairs written per receiver, and whether the radio flagged an ADC overload.
    /// </summary>
    public static int UnpackIq(ReadOnlySpan<byte> packet, int receivers, float[][] output, out bool overload)
    {
        overload = false;
        var perFrame = SamplesPerFrame(receivers);
        var slot = (6 * receivers) + 2;
        var written = 0;
        for (var f = 0; f < 2; f++)
        {
            var frame = packet.Slice(8 + (f * FrameLength), FrameLength);
            if (frame[0] != 0x7F || frame[1] != 0x7F || frame[2] != 0x7F)
            {
                continue;
            }

            // Status address 0: C1 bit 0 is the ADC overload flag.
            if ((frame[3] & 0xF8) == 0 && (frame[4] & 0x01) != 0)
            {
                overload = true;
            }

            var samples = frame[8..];
            for (var k = 0; k < perFrame; k++)
            {
                var at = k * slot;
                for (var r = 0; r < receivers; r++)
                {
                    var p = at + (6 * r);
                    var o = 2 * (written + k);
                    output[r][o] = Int24(samples[p..]) * (1f / 8388608f);
                    output[r][o + 1] = Int24(samples[(p + 3)..]) * (1f / 8388608f);
                }
            }

            written += perFrame;
        }

        return written;
    }

    private static int Int24(ReadOnlySpan<byte> b) => ((sbyte)b[0] << 16) | (b[1] << 8) | b[2];

    /// <summary>Control bytes for register 0: speed, duplex (receive frequencies apart from transmit) and the receiver count.</summary>
    public static byte[] ConfigControl(int sampleRate, int receivers) =>
        [AddressConfig, (byte)SpeedBits(sampleRate), 0, 0, (byte)(0x04 | ((receivers - 1) << 3))];

    public static byte[] FrequencyControl(byte address, double hz)
    {
        var bytes = new byte[5];
        bytes[0] = address;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), (uint)Math.Clamp(Math.Round(hz), 0, uint.MaxValue));
        return bytes;
    }

    /// <summary>
    /// Register 0x14's control bytes: on a Hermes-Lite 2 the LNA gain (−12 to +48 dB, C4 bit 6 set),
    /// on the others the step attenuator (0–31 dB, C4 bit 5 enables it).
    /// </summary>
    public static byte[] GainControl(bool hermesLite, OpenHpsdrGain gain) => hermesLite
        ? [AddressAttenuator, 0, 0, 0, (byte)(0x40 | (Math.Clamp(gain.LnaDb, -12, 48) + 12))]
        : [AddressAttenuator, 0, 0, 0, gain.AttenuationDb > 0 ? (byte)(0x20 | Math.Clamp(gain.AttenuationDb, 0, 31)) : (byte)0];
}

/// <summary>Front-end gain of an OpenHPSDR radio, shared by all its receivers.</summary>
/// <param name="LnaDb">Hermes-Lite 2: the AD9866's LNA gain, −12 to +48 dB.</param>
/// <param name="AttenuationDb">Hermes and ANAN: the step attenuator, 0–31 dB.</param>
public sealed record OpenHpsdrGain(int LnaDb = 20, int AttenuationDb = 0)
{
    public static OpenHpsdrGain Default { get; } = new();
}
