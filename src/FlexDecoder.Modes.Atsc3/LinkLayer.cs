using System.Buffers.Binary;
using System.Net;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// The Baseband Packet header (ATSC A/322:2026-06 §5.2.2): a 1- or 2-byte Base Field giving the
/// offset of the first ALP packet that starts in this packet, then, when the OFI says so, an
/// Optional Field and an Extension Field (a counter or padding). The payload, a fixed K_payload
/// bytes less this header, carries ALP packets back to back, the last of which may run on into the
/// next Baseband Packet.
/// </summary>
public readonly record struct BasebandHeader(int Pointer, int HeaderLength, int? Counter)
{
    /// <summary>A/322 §5.2.2.1: no ALP packet starts in this Baseband Packet.</summary>
    public const int NoPacketStarts = 8191;

    /// <summary>True when some ALP packet begins inside the payload.</summary>
    public bool HasPacketStart => Pointer != NoPacketStarts;

    /// <summary>Reads the header of one Baseband Packet; false when it cannot be valid.</summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out BasebandHeader header)
    {
        header = default;
        if (packet.Length < 1)
            return false;
        int b0 = packet[0];
        if ((b0 & 0x80) == 0)
        {
            // MODE 0: a 7-bit pointer, strictly below 128, no Optional or Extension Field.
            header = new BasebandHeader(b0 & 0x7F, 1, null);
            return header.Pointer < packet.Length - 1;
        }

        if (packet.Length < 2)
            return false;
        int pointer = (b0 & 0x7F) | ((packet[1] >> 2) << 7);
        int ofi = packet[1] & 0x03;
        int length = 2;
        int? counter = null;
        switch (ofi)
        {
            case 0:
                break;
            case 1: // Short Extension Mode: EXT_TYPE (3) EXT_LEN (5), 0..31 extension bytes.
            {
                if (packet.Length < 3)
                    return false;
                int type = packet[2] >> 5;
                int extLength = packet[2] & 0x1F;
                if (type == 0 && extLength >= 2 && packet.Length >= 5)
                    counter = (packet[3] << 8) | packet[4];
                length = 3 + extLength;
                break;
            }
            case 2: // Long Extension Mode: EXT_TYPE (3) EXT_LEN LSB (5), EXT_LEN MSB (8).
            {
                if (packet.Length < 4)
                    return false;
                int type = packet[2] >> 5;
                int extLength = (packet[2] & 0x1F) | (packet[3] << 5);
                if (type == 0 && extLength >= 2 && packet.Length >= 6)
                    counter = (packet[4] << 8) | packet[5];
                length = 4 + extLength;
                break;
            }
            default: // Mixed: NUM_EXT (3), total EXT_LEN (13), then N 2-byte headers and payloads.
            {
                if (packet.Length < 4)
                    return false;
                int count = packet[2] >> 5;
                int extLength = (packet[2] & 0x1F) | (packet[3] << 5);
                if (count < 2 || extLength < 2 * count || packet.Length < 4 + 2 * count)
                    return false;
                int offset = 4 + 2 * count;
                for (int i = 0; i < count; i++)
                {
                    int h = 4 + 2 * i;
                    int type = packet[h] >> 5;
                    int len = (packet[h] & 0x1F) | (packet[h + 1] << 5);
                    if (type == 0 && len >= 2 && offset + 2 <= packet.Length)
                        counter = (packet[offset] << 8) | packet[offset + 1];
                    offset += len;
                }
                length = 4 + extLength;
                break;
            }
        }

        header = new BasebandHeader(pointer, length, counter);
        return length <= packet.Length && (!header.HasPacketStart || length + pointer < packet.Length);
    }

    /// <summary>
    /// Writes a header for a Baseband Packet whose payload is <paramref name="payloadLength"/>
    /// bytes in a packet of <paramref name="packetLength"/> bytes, padding the header so the two
    /// fill the packet (A/322 §5.2.2.3.2), with an optional 16-bit counter.
    /// </summary>
    public static byte[] Build(int pointer, int payloadLength, int packetLength, int? counter = null)
    {
        int room = packetLength - payloadLength;
        if (pointer is < 0 or > NoPacketStarts)
            throw new ArgumentOutOfRangeException(nameof(pointer));
        bool shortForm = pointer < 128 && room == 1 && counter is null;
        if (shortForm)
            return [(byte)pointer];
        if (room < 2)
            throw new ArgumentException("A 2-byte Base Field does not fit.", nameof(payloadLength));

        var header = new byte[room];
        header[0] = (byte)(0x80 | (pointer & 0x7F));
        int extra = room - 2; // bytes for the Optional and Extension Fields together
        int ofi;
        if (extra == 0 && counter is null)
            ofi = 0;
        else if (extra >= 1 && extra - 1 <= 31 && (counter is null || extra - 1 >= 2))
        {
            ofi = 1;
            int extLength = extra - 1;
            int type = counter is null ? 7 : 0;
            header[2] = (byte)((type << 5) | extLength);
            if (counter is int c)
            {
                header[3] = (byte)(c >> 8);
                header[4] = (byte)c;
            }
        }
        else if (extra >= 2 && extra - 2 <= 8191 && (counter is null || extra - 2 >= 2))
        {
            ofi = 2;
            int extLength = extra - 2;
            int type = counter is null ? 7 : 0;
            header[2] = (byte)((type << 5) | (extLength & 0x1F));
            header[3] = (byte)(extLength >> 5);
            if (counter is int c)
            {
                header[4] = (byte)(c >> 8);
                header[5] = (byte)c;
            }
        }
        else
            throw new ArgumentException("This much padding cannot be signalled.", nameof(payloadLength));

        header[1] = (byte)(((pointer >> 7) << 2) | ofi);
        return header;
    }
}

/// <summary>A/330 Table 5.2: what an ALP packet carries.</summary>
public enum AlpPacketType
{
    Ipv4 = 0,
    CompressedIp = 2,
    LinkLayerSignaling = 4,
    TypeExtension = 6,
    MpegTs = 7,
}

/// <summary>
/// One whole input packet out of the ALP layer (ATSC A/330:2026-04), after any segments have been
/// joined and concatenations split: an IPv4 packet, a compressed IP packet, a link layer signalling
/// table, or a run of MPEG-2 TS packets (sync bytes restored, deleted headers not).
/// </summary>
public sealed record AlpPacket(AlpPacketType Type, byte[] Payload, int? SubStreamId = null,
    int? SignalingType = null, int? SignalingVersion = null, int? SignalingFormat = null,
    int? SignalingEncoding = null, int? ExtendedType = null, int TsPacketCount = 0, int DeletedNullPackets = 0)
{
    public static string TypeName(AlpPacketType type) => type switch
    {
        AlpPacketType.Ipv4 => "IPv4",
        AlpPacketType.CompressedIp => "compressed IP (ROHC-U)",
        AlpPacketType.LinkLayerSignaling => "link layer signalling",
        AlpPacketType.TypeExtension => "type extension",
        AlpPacketType.MpegTs => "MPEG-2 TS",
        _ => $"reserved ({(int)type})",
    };
}

/// <summary>
/// Reads the ALP packet stream out of the Baseband Packets of one PLP (A/322 §5.2.1, A/330 §5):
/// follows ALP packets that run on from one Baseband Packet into the next, rejoins segmented
/// packets and splits concatenated ones. After a lost or bad Baseband Packet it waits for the next
/// pointer before reading again.
/// </summary>
public sealed class AlpReader
{
    private readonly List<byte> _pending = [];
    private bool _synced;
    private int? _lastCounter;
    private readonly Dictionary<int, Segments> _segments = [];

    private sealed class Segments
    {
        public int Next;
        public readonly List<byte> Data = [];
        public AlpPacket? First;
    }

    /// <summary>ALP packets thrown away because they were damaged or their start was missed.</summary>
    public int Dropped { get; private set; }

    /// <summary>Forgets any packet in progress, as after a gap in the Baseband Packets.</summary>
    public void Reset()
    {
        _pending.Clear();
        _segments.Clear();
        _synced = false;
        _lastCounter = null;
    }

    /// <summary>Reads one Baseband Packet (descrambled, after BCH) and returns the packets it completes.</summary>
    public List<AlpPacket> Push(ReadOnlySpan<byte> basebandPacket)
    {
        var output = new List<AlpPacket>();
        if (!BasebandHeader.TryParse(basebandPacket, out var header))
        {
            if (_pending.Count > 0)
                Dropped++;
            Reset();
            return output;
        }

        // A counter that jumps means a Baseband Packet was lost: anything running on is broken.
        if (header.Counter is int counter)
        {
            if (_lastCounter is int last && counter != ((last + 1) & 0xFFFF))
            {
                if (_pending.Count > 0)
                    Dropped++;
                _pending.Clear();
                _segments.Clear();
                _synced = false;
            }
            _lastCounter = counter;
        }

        var payload = basebandPacket[header.HeaderLength..];
        int start = header.HasPacketStart ? header.Pointer : payload.Length;

        if (_synced && _pending.Count > 0)
        {
            foreach (byte b in payload[..start])
                _pending.Add(b);
            bool known = Alp.TryGetLength(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pending), out int length);
            if (header.HasPacketStart || (known && length <= _pending.Count) || length < 0)
            {
                // The packet that ran on must end exactly where the pointer says the next begins,
                // or, with no packet starting here, exactly at the end of what has arrived.
                var bytes = _pending.ToArray();
                _pending.Clear();
                if (known && length == bytes.Length)
                    Deliver(bytes, output);
                else
                {
                    Dropped++;
                    _synced = header.HasPacketStart;
                }
            }
        }

        if (!header.HasPacketStart)
            return output;

        _synced = true;
        _pending.Clear();
        int offset = start;
        while (offset < payload.Length)
        {
            var rest = payload[offset..];
            if (!Alp.TryGetLength(rest, out int length))
            {
                if (length < 0)
                {
                    // Not an ALP header: lose the rest of this Baseband Packet.
                    Dropped++;
                    _synced = false;
                    return output;
                }
                break; // header itself runs on
            }
            if (length > rest.Length)
                break;
            Deliver(rest[..length].ToArray(), output);
            offset += length;
        }
        for (int i = offset; i < payload.Length; i++)
            _pending.Add(payload[i]);
        return output;
    }

    private void Deliver(byte[] bytes, List<AlpPacket> output)
    {
        if (!Alp.TryRead(bytes, out var packets, out var segment))
        {
            Dropped++;
            return;
        }
        if (segment is not { } s)
        {
            output.AddRange(packets);
            return;
        }

        int key = s.Packet.SubStreamId ?? -1;
        if (s.SequenceNumber == 0)
            _segments[key] = new Segments { First = s.Packet };
        if (!_segments.TryGetValue(key, out var state) || state.Next != s.SequenceNumber)
        {
            _segments.Remove(key);
            Dropped++;
            return;
        }
        state.Data.AddRange(s.Packet.Payload);
        state.Next++;
        if (s.Last)
        {
            _segments.Remove(key);
            output.Add(state.First! with { Payload = state.Data.ToArray() });
        }
    }
}

/// <summary>One segment of an input packet split over several ALP packets (A/330 §5.1.2.2).</summary>
public readonly record struct AlpSegment(AlpPacket Packet, int SequenceNumber, bool Last);

/// <summary>ALP packet header reading and writing (ATSC A/330:2026-04 §5).</summary>
public static class Alp
{
    /// <summary>A/330 §5.4.2: a TS packet less its sync byte.</summary>
    public const int TsPacketLength = 187;

    /// <summary>
    /// The whole length of the ALP packet at the start of <paramref name="data"/>. False with
    /// <paramref name="length"/> 0 when more bytes are needed to tell, or −1 when the header cannot
    /// be valid.
    /// </summary>
    public static bool TryGetLength(ReadOnlySpan<byte> data, out int length)
    {
        length = 0;
        if (data.Length < 1)
            return false;
        int type = data[0] >> 5;
        if (type == 7)
        {
            int count = (data[0] >> 1) & 0x0F;
            if (count == 0)
                count = 16;
            bool ahf = (data[0] & 1) != 0;
            if (ahf && data.Length < 2)
                return false;
            bool hdm = ahf && (data[1] & 0x80) != 0;
            int payload = hdm ? TsPacketLength + (count - 1) * (TsPacketLength - 3) : count * TsPacketLength;
            length = (ahf ? 2 : 1) + payload;
            return true;
        }
        if (type is 1 or 3 or 5)
        {
            length = -1;
            return false;
        }
        if (!TryReadHeader(data, out var h, out bool needMore))
        {
            length = needMore ? 0 : -1;
            return false;
        }
        length = h.HeaderLength + h.PayloadLength;
        return true;
    }

    private readonly record struct Header(int Type, int HeaderLength, int PayloadLength, int Config,
        int SequenceNumber, bool Last, int[]? Components, int? Sid,
        int? SigType, int? SigVersion, int? SigFormat, int? SigEncoding, int? ExtendedType);

    private static bool TryReadHeader(ReadOnlySpan<byte> d, out Header header, out bool needMore)
    {
        header = default;
        needMore = false;
        if (d.Length < 2)
        {
            needMore = true;
            return false;
        }
        int type = d[0] >> 5;
        bool pc = (d[0] & 0x10) != 0;
        bool flag = (d[0] & 0x08) != 0;
        int length = ((d[0] & 0x07) << 8) | d[1];
        int offset = 2;
        bool sif = false, hef = false;
        int config; // 0 single, 1 segment, 2 concatenation
        int sequence = 0;
        bool last = false;
        int[]? components = null;

        if (!pc)
        {
            config = 0;
            if (flag)
            {
                if (d.Length < 3) { needMore = true; return false; }
                length |= (d[2] >> 3) << 11;
                sif = (d[2] & 0x02) != 0;
                hef = (d[2] & 0x01) != 0;
                offset = 3;
            }
        }
        else if (!flag)
        {
            config = 1;
            if (d.Length < 3) { needMore = true; return false; }
            sequence = d[2] >> 3;
            last = (d[2] & 0x04) != 0;
            sif = (d[2] & 0x02) != 0;
            hef = (d[2] & 0x01) != 0;
            offset = 3;
            if (sequence == 0 && last)
                return false;
        }
        else
        {
            config = 2;
            if (d.Length < 3) { needMore = true; return false; }
            length |= (d[2] >> 4) << 11;
            int count = ((d[2] >> 1) & 0x07) + 1; // length fields; packets = count + 1
            sif = (d[2] & 0x01) != 0;
            int bytes = (count * 12 + 7) / 8;
            if (d.Length < 3 + bytes) { needMore = true; return false; }
            components = new int[count + 1];
            int sum = 0;
            for (int i = 0; i < count; i++)
            {
                int bit = i * 12;
                int b = 3 + bit / 8;
                int v = bit % 8 == 0 ? (d[b] << 4) | (d[b + 1] >> 4) : ((d[b] & 0x0F) << 8) | d[b + 1];
                if (v == 0)
                    return false;
                components[i] = v;
                sum += v;
            }
            components[count] = length - sum;
            if (components[count] <= 0)
                return false;
            offset = 3 + bytes;
        }
        if (length == 0)
            return false;

        int? sigType = null, sigVersion = null, sigFormat = null, sigEncoding = null, extended = null;
        if (type == 4)
        {
            if (d.Length < offset + 5) { needMore = true; return false; }
            sigType = d[offset];
            // signaling_type_extension (16) is per table; not needed here.
            sigVersion = d[offset + 3];
            sigFormat = d[offset + 4] >> 6;
            sigEncoding = (d[offset + 4] >> 4) & 0x03;
            offset += 5;
        }
        else if (type == 6)
        {
            if (d.Length < offset + 2) { needMore = true; return false; }
            extended = BinaryPrimitives.ReadUInt16BigEndian(d[offset..]);
            offset += 2;
        }

        int? sid = null;
        if (sif)
        {
            if (d.Length < offset + 1) { needMore = true; return false; }
            sid = d[offset++];
        }
        if (hef)
        {
            if (d.Length < offset + 2) { needMore = true; return false; }
            offset += 2 + d[offset + 1] + 1;
        }

        header = new Header(type, offset, length, config, sequence, last, components, sid,
            sigType, sigVersion, sigFormat, sigEncoding, extended);
        return true;
    }

    /// <summary>
    /// Reads one whole ALP packet. Gives the input packets it carries, or, for a segment, the
    /// segment for the caller to join.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> data, out List<AlpPacket> packets, out AlpSegment? segment)
    {
        packets = [];
        segment = null;
        if (data.Length < 1)
            return false;
        int type = data[0] >> 5;
        if (type == 7)
            return TryReadTs(data, packets);
        if (!TryReadHeader(data, out var h, out _) || h.HeaderLength + h.PayloadLength != data.Length)
            return false;

        var payload = data[h.HeaderLength..];
        var template = new AlpPacket((AlpPacketType)type, [], h.Sid, h.SigType, h.SigVersion,
            h.SigFormat, h.SigEncoding, h.ExtendedType);
        switch (h.Config)
        {
            case 0:
                packets.Add(template with { Payload = payload.ToArray() });
                break;
            case 1:
                segment = new AlpSegment(template with { Payload = payload.ToArray() }, h.SequenceNumber, h.Last);
                break;
            default:
                int offset = 0;
                foreach (int n in h.Components!)
                {
                    packets.Add(template with { Payload = payload.Slice(offset, n).ToArray() });
                    offset += n;
                }
                break;
        }
        return true;
    }

    private static bool TryReadTs(ReadOnlySpan<byte> data, List<AlpPacket> packets)
    {
        if (!TryGetLength(data, out int length) || length != data.Length)
            return false;
        int count = (data[0] >> 1) & 0x0F;
        if (count == 0)
            count = 16;
        bool ahf = (data[0] & 1) != 0;
        bool hdm = ahf && (data[1] & 0x80) != 0;
        int dnp = ahf ? data[1] & 0x7F : 0;
        if (ahf && !hdm && dnp == 0)
            dnp = 128;
        var body = data[(ahf ? 2 : 1)..];
        var ts = new byte[count * 188];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            ts[i * 188] = 0x47;
            if (hdm && i > 0)
            {
                // A/330 §5.4.4: the first header again, continuity counter stepped on.
                ts.AsSpan(1, 3).CopyTo(ts.AsSpan(i * 188 + 1));
                int cc = ((ts[3] & 0x0F) + i) & 0x0F;
                ts[i * 188 + 3] = (byte)((ts[3] & 0xF0) | cc);
                body.Slice(offset, 184).CopyTo(ts.AsSpan(i * 188 + 4));
                offset += 184;
            }
            else
            {
                body.Slice(offset, 187).CopyTo(ts.AsSpan(i * 188 + 1));
                offset += 187;
            }
        }
        packets.Add(new AlpPacket(AlpPacketType.MpegTs, ts, TsPacketCount: count, DeletedNullPackets: dnp));
        return true;
    }

    /// <summary>A single-packet ALP header and payload (A/330 §5.1.1, §5.1.2.1).</summary>
    public static byte[] Single(AlpPacketType type, ReadOnlySpan<byte> payload, int? subStreamId = null,
        int signalingType = 1, int signalingVersion = 0, int signalingFormat = 0, int signalingEncoding = 0)
    {
        if (payload.Length is 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(payload));
        bool additional = payload.Length > 2047 || subStreamId is not null;
        var bytes = new List<byte>
        {
            (byte)(((int)type << 5) | (additional ? 0x08 : 0) | ((payload.Length >> 8) & 0x07)),
            (byte)payload.Length,
        };
        if (additional)
            bytes.Add((byte)(((payload.Length >> 11) << 3) | 0x04 | (subStreamId is null ? 0 : 0x02)));
        AddTypeHeader(bytes, type, signalingType, signalingVersion, signalingFormat, signalingEncoding);
        if (subStreamId is int sid)
            bytes.Add((byte)sid);
        bytes.AddRange(payload.ToArray());
        return [.. bytes];
    }

    /// <summary>Splits an input packet into segment ALP packets of at most <paramref name="segmentLength"/> payload bytes (A/330 §5.1.2.2).</summary>
    public static List<byte[]> Segment(AlpPacketType type, ReadOnlySpan<byte> payload, int segmentLength, int? subStreamId = null)
    {
        if (segmentLength is < 1 or > 2047)
            throw new ArgumentOutOfRangeException(nameof(segmentLength));
        int count = (payload.Length + segmentLength - 1) / segmentLength;
        if (count is < 2 or > 32)
            throw new ArgumentException("Between 2 and 32 segments are allowed.", nameof(segmentLength));
        var result = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            var part = payload.Slice(i * segmentLength, Math.Min(segmentLength, payload.Length - i * segmentLength));
            bool last = i == count - 1;
            var bytes = new List<byte>
            {
                (byte)(((int)type << 5) | 0x10 | ((part.Length >> 8) & 0x07)),
                (byte)part.Length,
                (byte)((i << 3) | (last ? 0x04 : 0) | (subStreamId is null ? 0 : 0x02)),
            };
            AddTypeHeader(bytes, type, 1, 0, 0, 0);
            if (subStreamId is int sid)
                bytes.Add((byte)sid);
            bytes.AddRange(part.ToArray());
            result.Add([.. bytes]);
        }
        return result;
    }

    /// <summary>Joins 2 to 9 input packets into one ALP packet (A/330 §5.1.2.3).</summary>
    public static byte[] Concatenate(AlpPacketType type, IReadOnlyList<byte[]> inputs, int? subStreamId = null)
    {
        if (inputs.Count is < 2 or > 9)
            throw new ArgumentOutOfRangeException(nameof(inputs));
        int total = inputs.Sum(p => p.Length);
        if (total > 32767 || inputs.Take(inputs.Count - 1).Any(p => p.Length is 0 or > 4095) || inputs[^1].Length == 0)
            throw new ArgumentException("Packet lengths cannot be signalled.", nameof(inputs));
        int count = inputs.Count - 2;
        var bytes = new List<byte>
        {
            (byte)(((int)type << 5) | 0x18 | ((total >> 8) & 0x07)),
            (byte)total,
            (byte)(((total >> 11) << 4) | (count << 1) | (subStreamId is null ? 0 : 1)),
        };
        int fields = count + 1;
        var lengths = new byte[(fields * 12 + 7) / 8];
        for (int i = 0; i < fields; i++)
        {
            int v = inputs[i].Length, bit = i * 12, b = bit / 8;
            if (bit % 8 == 0)
            {
                lengths[b] = (byte)(v >> 4);
                lengths[b + 1] |= (byte)((v & 0x0F) << 4);
            }
            else
            {
                lengths[b] |= (byte)(v >> 8);
                lengths[b + 1] = (byte)v;
            }
        }
        bytes.AddRange(lengths);
        AddTypeHeader(bytes, type, 1, 0, 0, 0);
        if (subStreamId is int sid)
            bytes.Add((byte)sid);
        foreach (var p in inputs)
            bytes.AddRange(p);
        return [.. bytes];
    }

    private static void AddTypeHeader(List<byte> bytes, AlpPacketType type, int sigType, int sigVersion, int format, int encoding)
    {
        if (type == AlpPacketType.LinkLayerSignaling)
            bytes.AddRange([(byte)sigType, 0xFF, 0xFF, (byte)sigVersion, (byte)((format << 6) | (encoding << 4) | 0x0F)]);
        else if (type == AlpPacketType.TypeExtension)
            bytes.AddRange([0, 0]);
    }

    /// <summary>
    /// Lays an ALP packet stream into Baseband Packets of <paramref name="packetLength"/> bytes
    /// (K_payload/8), splitting packets across them and padding the last (A/322 §5.2.1).
    /// </summary>
    public static List<byte[]> ToBasebandPackets(IEnumerable<byte[]> alpPackets, int packetLength, bool counter = false)
    {
        var result = new List<byte[]>();
        var queue = new Queue<byte[]>(alpPackets);
        byte[]? carry = null;
        int carryOffset = 0;
        int n = 0;
        while (carry is not null || queue.Count > 0)
        {
            // Lay out the payload with a provisional 2-byte header, then size the real header.
            int headerGuess = counter ? 5 : 2;
            int room = packetLength - headerGuess;
            var payload = new List<byte>();
            int pointer = BasebandHeader.NoPacketStarts;
            if (carry is not null)
            {
                int take = Math.Min(room, carry.Length - carryOffset);
                payload.AddRange(carry.AsSpan(carryOffset, take).ToArray());
                carryOffset += take;
                if (carryOffset == carry.Length)
                    carry = null;
            }
            while (carry is null && queue.Count > 0 && payload.Count < room)
            {
                var next = queue.Dequeue();
                if (pointer == BasebandHeader.NoPacketStarts)
                    pointer = payload.Count;
                int take = Math.Min(room - payload.Count, next.Length);
                payload.AddRange(next.AsSpan(0, take).ToArray());
                if (take < next.Length)
                {
                    carry = next;
                    carryOffset = take;
                }
            }
            var header = BasebandHeader.Build(pointer, payload.Count, packetLength, counter ? n & 0xFFFF : null);
            result.Add([.. header, .. payload]);
            n++;
        }
        return result;
    }
}

/// <summary>An IPv4/UDP datagram (RFC 791, RFC 768) as carried in an ALP packet.</summary>
public sealed record UdpDatagram(IPAddress Source, IPAddress Destination, int SourcePort, int DestinationPort, byte[] Payload)
{
    /// <summary>A/331 §6.1: LLS is sent to 224.0.23.60 port 4937.</summary>
    public static readonly IPAddress LlsAddress = IPAddress.Parse("224.0.23.60");

    /// <summary>A/331 §6.1: the LLS destination port.</summary>
    public const int LlsPort = 4937;

    public bool IsLls => DestinationPort == LlsPort && Destination.Equals(LlsAddress);

    /// <summary>
    /// Reads an unfragmented IPv4 packet carrying UDP. False for anything else, for a fragment, or
    /// when the header checksum or a non-zero UDP checksum is wrong.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> ip, out UdpDatagram datagram)
    {
        datagram = null!;
        if (ip.Length < 28 || ip[0] >> 4 != 4)
            return false;
        int ihl = (ip[0] & 0x0F) * 4;
        int total = BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
        if (ihl < 20 || total < ihl + 8 || total > ip.Length || ip[9] != 17)
            return false;
        int flagsOffset = BinaryPrimitives.ReadUInt16BigEndian(ip[6..]);
        if ((flagsOffset & 0x3FFF) != 0)
            return false; // MF set or a later fragment
        if (Checksum(ip[..ihl], 0) != 0)
            return false;

        var udp = ip[ihl..total];
        int length = BinaryPrimitives.ReadUInt16BigEndian(udp[4..]);
        if (length < 8 || length > udp.Length)
            return false;
        udp = udp[..length];
        int sum = BinaryPrimitives.ReadUInt16BigEndian(udp[6..]);
        if (sum != 0 && Checksum(udp, PseudoHeader(ip[12..16], ip[16..20], length)) != 0)
            return false;

        datagram = new UdpDatagram(new IPAddress(ip[12..16]), new IPAddress(ip[16..20]),
            BinaryPrimitives.ReadUInt16BigEndian(udp), BinaryPrimitives.ReadUInt16BigEndian(udp[2..]),
            udp[8..].ToArray());
        return true;
    }

    /// <summary>The datagram as an IPv4 packet with both checksums filled in.</summary>
    public byte[] ToIpv4(int ttl = 1, int identification = 0)
    {
        int udpLength = 8 + Payload.Length;
        var ip = new byte[20 + udpLength];
        ip[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(2), (ushort)ip.Length);
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(4), (ushort)identification);
        ip[6] = 0x40; // DF
        ip[8] = (byte)ttl;
        ip[9] = 17;
        Source.GetAddressBytes().CopyTo(ip, 12);
        Destination.GetAddressBytes().CopyTo(ip, 16);
        BinaryPrimitives.WriteUInt16BigEndian(ip.AsSpan(10), Checksum(ip.AsSpan(0, 20), 0));

        var udp = ip.AsSpan(20);
        BinaryPrimitives.WriteUInt16BigEndian(udp, (ushort)SourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[2..], (ushort)DestinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[4..], (ushort)udpLength);
        Payload.CopyTo(udp[8..]);
        ushort sum = Checksum(udp, PseudoHeader(ip.AsSpan(12, 4), ip.AsSpan(16, 4), udpLength));
        BinaryPrimitives.WriteUInt16BigEndian(udp[6..], sum == 0 ? (ushort)0xFFFF : sum);
        return ip;
    }

    private static uint PseudoHeader(ReadOnlySpan<byte> source, ReadOnlySpan<byte> destination, int length)
    {
        uint sum = 0;
        for (int i = 0; i < 4; i += 2)
            sum += (uint)((source[i] << 8) | source[i + 1]) + (uint)((destination[i] << 8) | destination[i + 1]);
        return sum + 17 + (uint)length;
    }

    private static ushort Checksum(ReadOnlySpan<byte> data, uint sum)
    {
        for (int i = 0; i + 1 < data.Length; i += 2)
            sum += (uint)((data[i] << 8) | data[i + 1]);
        if ((data.Length & 1) != 0)
            sum += (uint)(data[^1] << 8);
        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }
}

/// <summary>One multicast of a Link Mapping Table and the PLP carrying it (A/330 §7.1.1, Table 7.2).</summary>
public sealed record LinkMapping(int PlpId, IPAddress Source, IPAddress Destination, int SourcePort, int DestinationPort,
    int? SubStreamId, int? ContextId);

/// <summary>The Link Mapping Table (A/330 §7.1.1): which PLP carries each UDP/IPv4 multicast.</summary>
public sealed record LinkMappingTable(IReadOnlyList<LinkMapping> Mappings)
{
    /// <summary>signaling_type of the LMT (A/330 Table 5.12).</summary>
    public const int SignalingType = 0x01;

    public static bool TryParse(ReadOnlySpan<byte> d, out LinkMappingTable table)
    {
        table = null!;
        if (d.Length < 1)
            return false;
        int plps = (d[0] >> 2) + 1;
        int offset = 1;
        var mappings = new List<LinkMapping>();
        for (int i = 0; i < plps; i++)
        {
            if (offset + 2 > d.Length)
                return false;
            int plp = d[offset] >> 2;
            int count = d[offset + 1];
            offset += 2;
            for (int j = 0; j < count; j++)
            {
                if (offset + 13 > d.Length)
                    return false;
                var source = new IPAddress(d.Slice(offset, 4));
                var destination = new IPAddress(d.Slice(offset + 4, 4));
                int sourcePort = BinaryPrimitives.ReadUInt16BigEndian(d[(offset + 8)..]);
                int destinationPort = BinaryPrimitives.ReadUInt16BigEndian(d[(offset + 10)..]);
                bool sidFlag = (d[offset + 12] & 0x80) != 0, compressed = (d[offset + 12] & 0x40) != 0;
                offset += 13;
                int? sid = null, context = null;
                if (sidFlag)
                {
                    if (offset >= d.Length) return false;
                    sid = d[offset++];
                }
                if (compressed)
                {
                    if (offset >= d.Length) return false;
                    context = d[offset++];
                }
                mappings.Add(new LinkMapping(plp, source, destination, sourcePort, destinationPort, sid, context));
            }
        }
        table = new LinkMappingTable(mappings);
        return true;
    }

    public byte[] ToBytes()
    {
        var byPlp = Mappings.GroupBy(m => m.PlpId).ToList();
        var bytes = new List<byte> { (byte)(((byPlp.Count - 1) << 2) | 0x03) };
        foreach (var group in byPlp)
        {
            bytes.Add((byte)((group.Key << 2) | 0x03));
            bytes.Add((byte)group.Count());
            foreach (var m in group)
            {
                bytes.AddRange(m.Source.GetAddressBytes());
                bytes.AddRange(m.Destination.GetAddressBytes());
                bytes.Add((byte)(m.SourcePort >> 8)); bytes.Add((byte)m.SourcePort);
                bytes.Add((byte)(m.DestinationPort >> 8)); bytes.Add((byte)m.DestinationPort);
                bytes.Add((byte)((m.SubStreamId is null ? 0 : 0x80) | (m.ContextId is null ? 0 : 0x40) | 0x3F));
                if (m.SubStreamId is int sid) bytes.Add((byte)sid);
                if (m.ContextId is int cid) bytes.Add((byte)cid);
            }
        }
        return [.. bytes];
    }
}
