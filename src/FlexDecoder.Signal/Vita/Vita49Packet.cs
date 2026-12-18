using System.Buffers.Binary;

namespace FlexDecoder.Signal.Vita;

/// <summary>VITA-49 packet types (header bits 31–28).</summary>
public enum Vita49PacketType
{
    IfData = 0,
    IfDataWithStreamId = 1,
    ExtensionData = 2,
    ExtensionDataWithStreamId = 3,
    IfContext = 4,
    ExtensionContext = 5,
}

/// <summary>
/// A parsed VITA-49 packet. Header fields are big-endian per the standard. The payload is
/// returned as raw bytes: how to read it depends on the stream.
/// </summary>
public readonly record struct Vita49Packet(
    Vita49PacketType Type,
    int PacketCount,
    uint? StreamId,
    uint? Oui,
    ushort? InformationClassCode,
    ushort? PacketClassCode,
    uint? IntegerTimestamp,
    ulong? FractionalTimestamp,
    ReadOnlyMemory<byte> Payload,
    uint? Trailer)
{
    public bool IsData => Type is Vita49PacketType.IfData or Vita49PacketType.IfDataWithStreamId
        or Vita49PacketType.ExtensionData or Vita49PacketType.ExtensionDataWithStreamId;

    /// <summary>The full 32-bit class word (information class code, packet class code), as FlexRadio writes it.</summary>
    public uint? ClassIdLow => InformationClassCode is { } info && PacketClassCode is { } pkt ? ((uint)info << 16) | pkt : null;

    /// <summary>Parses one packet from a UDP datagram. Returns false if it is not a well-formed VITA-49 packet.</summary>
    public static bool TryParse(ReadOnlyMemory<byte> datagram, out Vita49Packet packet)
    {
        packet = default;
        var span = datagram.Span;
        if (span.Length < 4)
        {
            return false;
        }

        var header = BinaryPrimitives.ReadUInt32BigEndian(span);
        var type = (Vita49PacketType)(header >> 28);
        if (type > Vita49PacketType.ExtensionContext)
        {
            return false;
        }

        var classIdPresent = (header & (1u << 27)) != 0;
        var trailerPresent = (header & (1u << 26)) != 0 && type is not (Vita49PacketType.IfContext or Vita49PacketType.ExtensionContext);
        var tsi = (header >> 22) & 0x3;
        var tsf = (header >> 20) & 0x3;
        var packetCount = (int)((header >> 16) & 0xF);
        var sizeWords = (int)(header & 0xFFFF);
        var sizeBytes = sizeWords * 4;

        if (sizeWords == 0 || sizeBytes > span.Length)
        {
            return false;
        }

        var offset = 4;
        uint? streamId = null;
        if (type is not (Vita49PacketType.IfData or Vita49PacketType.ExtensionData))
        {
            if (!TryReadWord(span, sizeBytes, ref offset, out var sid))
            {
                return false;
            }

            streamId = sid;
        }

        uint? oui = null;
        ushort? infoClass = null, packetClass = null;
        if (classIdPresent)
        {
            if (!TryReadWord(span, sizeBytes, ref offset, out var w1) || !TryReadWord(span, sizeBytes, ref offset, out var w2))
            {
                return false;
            }

            oui = w1 & 0x00FFFFFF;
            infoClass = (ushort)(w2 >> 16);
            packetClass = (ushort)(w2 & 0xFFFF);
        }

        uint? intTs = null;
        if (tsi != 0)
        {
            if (!TryReadWord(span, sizeBytes, ref offset, out var ts))
            {
                return false;
            }

            intTs = ts;
        }

        ulong? fracTs = null;
        if (tsf != 0)
        {
            if (!TryReadWord(span, sizeBytes, ref offset, out var hi) || !TryReadWord(span, sizeBytes, ref offset, out var lo))
            {
                return false;
            }

            fracTs = ((ulong)hi << 32) | lo;
        }

        var payloadEnd = sizeBytes - (trailerPresent ? 4 : 0);
        if (payloadEnd < offset)
        {
            return false;
        }

        uint? trailer = trailerPresent ? BinaryPrimitives.ReadUInt32BigEndian(span[payloadEnd..]) : null;

        packet = new Vita49Packet(type, packetCount, streamId, oui, infoClass, packetClass, intTs, fracTs,
            datagram[offset..payloadEnd], trailer);
        return true;
    }

    private static bool TryReadWord(ReadOnlySpan<byte> span, int limit, ref int offset, out uint value)
    {
        value = 0;
        if (offset + 4 > limit)
        {
            return false;
        }

        value = BinaryPrimitives.ReadUInt32BigEndian(span[offset..]);
        offset += 4;
        return true;
    }
}
