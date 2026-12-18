using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Atsc3;

// MMTP is ISO/IEC 23008-1, which is not freely available. The layouts here follow ARIB STD-B60
// (version 1.13), a published standard that restates them for MMT broadcasting, cross-checked
// with what A/331 §7.2 and §7.2.4.3 say of them. Where B60 profiles ISO (it narrows
// asset_id_length to 8 bits, where A/331's descriptors carry the ISO-style 32-bit length) both
// forms are read.

/// <summary>
/// One MMTP packet, header version 0 (ARIB STD-B60 §6.4.1.1, Table 6-4). Only signalling payloads
/// (type 0x02) are ever opened; MPU payloads (media) are left alone.
/// </summary>
public sealed record MmtpPacket(int FecType, bool RandomAccess, int PayloadType, int PacketId, uint Timestamp,
    uint SequenceNumber, uint? PacketCounter, byte[] Payload)
{
    /// <summary>Payload type 0x00: a fragment of an MPU (media).</summary>
    public const int MpuPayload = 0x00;

    /// <summary>Payload type 0x02: one or more signalling messages.</summary>
    public const int SignalingPayload = 0x02;

    /// <summary>Reads a packet; <paramref name="version"/> is the header's version even when it is not one this reads.</summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out MmtpPacket packet, out int version)
    {
        packet = null!;
        version = d.Length > 0 ? d[0] >> 6 : -1;
        if (d.Length < 12 || version != 0)
            return false;
        bool counter = (d[0] & 0x20) != 0;
        int fec = (d[0] >> 3) & 3;
        bool extension = (d[0] & 0x02) != 0;
        bool rap = (d[0] & 0x01) != 0;
        int type = d[1] & 0x3F;
        int packetId = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        uint timestamp = BinaryPrimitives.ReadUInt32BigEndian(d[4..]);
        uint sequence = BinaryPrimitives.ReadUInt32BigEndian(d[8..]);
        int position = 12;
        uint? packetCounter = null;
        if (counter)
        {
            if (d.Length < position + 4)
                return false;
            packetCounter = BinaryPrimitives.ReadUInt32BigEndian(d[position..]);
            position += 4;
        }
        if (extension)
        {
            if (d.Length < position + 4)
                return false;
            position += 4 + BinaryPrimitives.ReadUInt16BigEndian(d[(position + 2)..]);
            if (position > d.Length)
                return false;
        }
        packet = new MmtpPacket(fec, rap, type, packetId, timestamp, sequence, packetCounter, d[position..].ToArray());
        return true;
    }

    public byte[] ToBytes()
    {
        int header = PacketCounter is null ? 12 : 16;
        var b = new byte[header + Payload.Length];
        b[0] = (byte)((PacketCounter is null ? 0 : 0x20) | ((FecType & 3) << 3) | (RandomAccess ? 1 : 0));
        b[1] = (byte)(PayloadType & 0x3F);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)PacketId);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), Timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), SequenceNumber);
        if (PacketCounter is uint c)
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), c);
        Payload.CopyTo(b, header);
        return b;
    }
}

/// <summary>
/// The payload of a signalling MMTP packet (ARIB STD-B60 Table 6-1, payload_type 0x02): one whole
/// message, a fragment of one, or several whole messages each with its length.
/// </summary>
public sealed record MmtpSignalingPayload(int Fragmentation, bool LongLengths, bool Aggregated, int FragmentCounter, IReadOnlyList<byte[]> Messages)
{
    /// <summary>fragmentation_indicator (B60 Table 6-3).</summary>
    public const int Whole = 0, First = 1, Middle = 2, Last = 3;

    public static bool TryParse(ReadOnlySpan<byte> d, out MmtpSignalingPayload payload)
    {
        payload = null!;
        if (d.Length < 2)
            return false;
        int fragmentation = d[0] >> 6;
        bool longLengths = (d[0] & 0x02) != 0;
        bool aggregated = (d[0] & 0x01) != 0;
        int counter = d[1];
        var messages = new List<byte[]>();
        if (!aggregated)
            messages.Add(d[2..].ToArray());
        else
        {
            if (fragmentation != Whole)
                return false; // aggregated messages are whole
            int position = 2, size = longLengths ? 4 : 2;
            while (position < d.Length)
            {
                if (position + size > d.Length)
                    return false;
                long length = longLengths ? BinaryPrimitives.ReadUInt32BigEndian(d[position..]) : BinaryPrimitives.ReadUInt16BigEndian(d[position..]);
                position += size;
                if (length > d.Length - position)
                    return false;
                messages.Add(d.Slice(position, (int)length).ToArray());
                position += (int)length;
            }
        }
        payload = new MmtpSignalingPayload(fragmentation, longLengths, aggregated, counter, messages);
        return true;
    }

    /// <summary>Payloads carrying one message, split into pieces of at most <paramref name="chunk"/> bytes.</summary>
    public static List<byte[]> Split(byte[] message, int chunk = 1400)
    {
        if (message.Length <= chunk)
            return [[0, 0, .. message]];
        int parts = (message.Length + chunk - 1) / chunk;
        var output = new List<byte[]>(parts);
        for (int i = 0; i < parts; i++)
        {
            int fi = i == 0 ? First : i == parts - 1 ? Last : Middle;
            int remaining = (parts - 1 - i) % 255;
            var piece = message.AsSpan(i * chunk, Math.Min(chunk, message.Length - (i * chunk)));
            output.Add([(byte)(fi << 6), (byte)remaining, .. piece]);
        }
        return output;
    }

    /// <summary>A payload carrying several whole messages.</summary>
    public static byte[] Aggregate(IEnumerable<byte[]> messages, bool longLengths = false)
    {
        var b = new List<byte> { (byte)((longLengths ? 0x02 : 0) | 0x01), 0 };
        foreach (var m in messages)
        {
            if (longLengths)
                b.AddRange([(byte)(m.Length >> 24), (byte)(m.Length >> 16), (byte)(m.Length >> 8), (byte)m.Length]);
            else
                b.AddRange([(byte)(m.Length >> 8), (byte)m.Length]);
            b.AddRange(m);
        }
        return [.. b];
    }
}

/// <summary>
/// Puts fragmented signalling messages back together, per MMTP session and packet_id. A fragment
/// is taken only if it follows on: its packet_sequence_number is the next one and its
/// fragment_counter one less (B60 counts it modulo 255).
/// </summary>
public sealed class MmtpMessageAssembler
{
    public const int MaxMessageBytes = 1 << 20;
    public const int MaxPending = 64;

    private readonly Dictionary<(string Session, int PacketId), Partial> _partial = [];

    /// <summary>Messages lost to a missing, repeated or out-of-order fragment.</summary>
    public int Dropped { get; private set; }

    public void Reset() => _partial.Clear();

    public List<byte[]> Push(string session, MmtpPacket packet, MmtpSignalingPayload payload)
    {
        var output = new List<byte[]>();
        var key = (session, packet.PacketId);
        switch (payload.Fragmentation)
        {
            case MmtpSignalingPayload.Whole:
                if (_partial.Remove(key))
                    Dropped++;
                output.AddRange(payload.Messages);
                break;
            case MmtpSignalingPayload.First:
                if (_partial.Remove(key))
                    Dropped++;
                if (_partial.Count >= MaxPending)
                {
                    _partial.Clear();
                    Dropped += MaxPending;
                }
                var data = new MemoryStream();
                data.Write(payload.Messages[0]);
                _partial[key] = new Partial(unchecked(packet.SequenceNumber + 1), payload.FragmentCounter, data);
                break;
            default:
                if (!_partial.TryGetValue(key, out var p))
                {
                    Dropped++;
                    break;
                }
                int expected = p.Counter == 0 ? 254 : p.Counter - 1;
                if (packet.SequenceNumber != p.NextSequence || payload.FragmentCounter != expected
                    || p.Data.Length + payload.Messages[0].Length > MaxMessageBytes
                    || (payload.Fragmentation == MmtpSignalingPayload.Last && payload.FragmentCounter != 0))
                {
                    _partial.Remove(key);
                    Dropped++;
                    break;
                }
                p.Data.Write(payload.Messages[0]);
                if (payload.Fragmentation == MmtpSignalingPayload.Last)
                {
                    _partial.Remove(key);
                    output.Add(p.Data.ToArray());
                }
                else
                    _partial[key] = p with { NextSequence = unchecked(packet.SequenceNumber + 1), Counter = payload.FragmentCounter };
                break;
        }
        return output;
    }

    private sealed record Partial(uint NextSequence, int Counter, MemoryStream Data);
}

/// <summary>
/// An MMT signalling message: message_id, version, length and payload (B60 §7.2.3). The length
/// field is 32 bits for the PA and MPI messages, the 0x7000–0x7FFF and 0xF000–0xFFFF ranges
/// (B60 Table 4-6) and A/331's mmt_atsc3_message and signed_mmt_message; otherwise 16.
/// </summary>
public sealed record MmtMessage(int MessageId, int Version, byte[] Payload)
{
    public const int PaMessage = 0x0000;
    public const int Ma3Message = 0x8100;
    public const int SignedMessage = 0x8101;

    /// <summary>MPT messages (B60 Table 4-6 gives 0x0010–0x001F; ISO's table ids run to 0x20, so that is taken too).</summary>
    public static bool IsMpt(int id) => id is >= 0x0010 and <= 0x0020;

    public static bool IsMpi(int id) => id is >= 0x0001 and <= 0x000F;

    public static int LengthSize(int id) =>
        id == PaMessage || IsMpi(id) || id is >= 0x7000 and <= 0x7FFF || id is Ma3Message or SignedMessage || id >= 0xF000 ? 4 : 2;

    public string Name => MessageId switch
    {
        PaMessage => "PA message",
        Ma3Message => "MA3 message",
        SignedMessage => "signed message",
        0x8000 => "M2 section message",
        0x8001 => "CA message",
        0x0200 => "CRI message",
        0x0201 => "DCI message",
        0x0202 => "AL-FEC message",
        0x0203 => "HRBM message",
        _ when IsMpt(MessageId) => "MPT message",
        _ when IsMpi(MessageId) => "MPI message",
        _ => $"message 0x{MessageId:X4}",
    };

    public static bool TryParse(ReadOnlySpan<byte> d, out MmtMessage message, out int consumed)
    {
        message = null!;
        consumed = 0;
        if (d.Length < 3)
            return false;
        int id = BinaryPrimitives.ReadUInt16BigEndian(d);
        int size = LengthSize(id);
        if (d.Length < 3 + size)
            return false;
        long length = size == 4 ? BinaryPrimitives.ReadUInt32BigEndian(d[3..]) : BinaryPrimitives.ReadUInt16BigEndian(d[3..]);
        if (length > d.Length - 3 - size)
            return false;
        consumed = 3 + size + (int)length;
        message = new MmtMessage(id, d[2], d.Slice(3 + size, (int)length).ToArray());
        return true;
    }

    public byte[] ToBytes()
    {
        int size = LengthSize(MessageId);
        var b = new byte[3 + size + Payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)MessageId);
        b[2] = (byte)Version;
        if (size == 4)
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(3), (uint)Payload.Length);
        else
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(3), (ushort)Payload.Length);
        Payload.CopyTo(b, 3 + size);
        return b;
    }

    /// <summary>
    /// The message_instance() of a signed_mmt_message() (A/331 §7.2.4.3, Table 7.41) and its
    /// signature length. The signature (A/360) is not checked.
    /// </summary>
    public (MmtMessage Instance, int SignatureLength) Unsign()
    {
        if (!TryParse(Payload, out var inner, out int used))
            throw new FormatException("signed message: no message instance");
        int signature = used + 2 <= Payload.Length ? BinaryPrimitives.ReadUInt16BigEndian(Payload.AsSpan(used)) : 0;
        return (inner, signature);
    }

    public static MmtMessage Sign(MmtMessage instance, int version, byte[] signature) =>
        new(SignedMessage, version, [.. instance.ToBytes(), (byte)(signature.Length >> 8), (byte)signature.Length, .. signature]);

    /// <summary>The tables of a PA message (B60 Table 7-1): id, version and bytes of each.</summary>
    public List<(int TableId, int Version, byte[] Table)> PaTables()
    {
        var p = Payload;
        if (p.Length < 1)
            throw new FormatException("PA message: empty");
        int n = p[0], position = 1;
        var headers = new List<(int Id, int Version, int Length)>();
        for (int i = 0; i < n; i++)
        {
            if (position + 4 > p.Length)
                throw new FormatException("PA message: table list runs past the end");
            headers.Add((p[position], p[position + 1], BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(position + 2))));
            position += 4;
        }
        var tables = new List<(int, int, byte[])>();
        foreach (var h in headers)
        {
            // table_length counts the whole table, header included (B60 §7.2.3.1).
            if (position + h.Length > p.Length)
                throw new FormatException("PA message: a table runs past the end");
            tables.Add((h.Id, h.Version, p.AsSpan(position, h.Length).ToArray()));
            position += h.Length;
        }
        return tables;
    }

    public static MmtMessage Pa(int version, params byte[][] tables)
    {
        var b = new List<byte> { (byte)tables.Length };
        foreach (var t in tables)
            b.AddRange([t[0], t[1], (byte)(t.Length >> 8), (byte)t.Length]);
        foreach (var t in tables)
            b.AddRange(t);
        return new MmtMessage(PaMessage, version, [.. b]);
    }
}

/// <summary>Where an asset's packets are (B60 Table 7-9, MMT_general_location_info).</summary>
public sealed record MmtLocation(int Type, int? PacketId = null, string? Source = null, string? Destination = null, int? Port = null, string? Url = null)
{
    public override string ToString()
    {
        var inv = CultureInfo.InvariantCulture;
        string pid = PacketId is int p ? $"packet_id 0x{p.ToString("X4", inv)}" : "";
        return Type switch
        {
            0x00 => pid + " in this session",
            0x01 or 0x02 => $"{pid} at {(Source is null ? "" : Source + " → ")}{Destination}:{Port?.ToString(inv)}",
            0x03 => $"MPEG-2 TS PID 0x{PacketId?.ToString("X4", inv)}",
            0x04 => $"MPEG-2 TS PID 0x{PacketId?.ToString("X4", inv)} over IPv6 {Destination}:{Port?.ToString(inv)}",
            0x05 => "URL " + Url,
            _ => $"location type {Type.ToString(inv)}",
        };
    }
}

/// <summary>An asset (a component) of an MMT package.</summary>
public sealed record MmtAsset(int IdentifierType, uint IdScheme, string AssetId, string AssetType, IReadOnlyList<MmtLocation> Locations, int DescriptorBytes)
{
    /// <summary>The packet_id of its first location in an MMTP flow.</summary>
    public int? PacketId => Locations.FirstOrDefault(l => l.Type is 0x00 or 0x01 or 0x02)?.PacketId;
}

/// <summary>
/// An MP table (B60 §7.3.3.1, Table 7-6): the package's id and its assets with their locations.
/// <paramref name="ShortAssetIds"/> says the asset_id_length was B60's 8-bit form rather than
/// ISO's 32-bit one.
/// </summary>
public sealed record MmtPackageTable(int TableId, int Version, int Mode, string PackageId, IReadOnlyList<MmtAsset> Assets, bool ShortAssetIds)
{
    public const int CompleteTable = 0x20;

    public static bool IsMpt(int tableId) => tableId is >= 0x11 and <= 0x20;

    public bool Complete => TableId == CompleteTable;

    public static MmtPackageTable Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4 || !IsMpt(d[0]))
            throw new FormatException("not an MP table");
        int length = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        if (4 + length > d.Length)
            throw new FormatException("MP table runs past its message");
        var body = d.Slice(4, length);
        try
        {
            return Parse(d[0], d[1], body, shortIds: false);
        }
        catch (FormatException first)
        {
            try
            {
                return Parse(d[0], d[1], body, shortIds: true);
            }
            catch (FormatException)
            {
                throw first;
            }
        }
    }

    private static MmtPackageTable Parse(int tableId, int version, ReadOnlySpan<byte> body, bool shortIds)
    {
        var r = new Reader(body);
        int mode = r.U8() & 3;
        string packageId = Text(r.Bytes(r.U8()));
        r.Bytes(r.U16()); // MPT descriptors
        int n = r.U8();
        var assets = new List<MmtAsset>(n);
        for (int i = 0; i < n; i++)
        {
            int identifierType = r.U8();
            uint scheme = r.U32();
            uint idLength = shortIds ? (uint)r.U8() : r.U32();
            if (idLength > (uint)r.Remaining)
                throw new FormatException("asset_id runs past the table");
            string assetId = Text(r.Bytes((int)idLength));
            string assetType = Encoding.ASCII.GetString(r.Bytes(4));
            if ((r.U8() & 1) != 0)
                throw new FormatException("asset_clock_relation_flag is set; B60 does not give the fields that follow");
            int count = r.U8();
            var locations = new List<MmtLocation>(count);
            for (int j = 0; j < count; j++)
                locations.Add(Location(ref r));
            int descriptors = r.U16();
            r.Bytes(descriptors);
            assets.Add(new MmtAsset(identifierType, scheme, assetId, assetType, locations, descriptors));
        }
        if (r.Remaining != 0)
            throw new FormatException($"{r.Remaining} bytes left after the assets");
        return new MmtPackageTable(tableId, version, mode, packageId, assets, shortIds);
    }

    private static MmtLocation Location(ref Reader r)
    {
        int type = r.U8();
        switch (type)
        {
            case 0x00:
                return new MmtLocation(type, PacketId: r.U16());
            case 0x01:
            {
                var src = new IPAddress(r.Bytes(4)).ToString();
                var dst = new IPAddress(r.Bytes(4)).ToString();
                int port = r.U16();
                return new MmtLocation(type, r.U16(), src, dst, port);
            }
            case 0x02:
            {
                var src = new IPAddress(r.Bytes(16)).ToString();
                var dst = new IPAddress(r.Bytes(16)).ToString();
                int port = r.U16();
                return new MmtLocation(type, r.U16(), src, dst, port);
            }
            case 0x03:
                r.U16(); // network_id
                r.U16(); // transport_stream_id
                return new MmtLocation(type, PacketId: r.U16() & 0x1FFF);
            case 0x04:
            {
                var src = new IPAddress(r.Bytes(16)).ToString();
                var dst = new IPAddress(r.Bytes(16)).ToString();
                int port = r.U16();
                return new MmtLocation(type, r.U16() & 0x1FFF, src, dst, port);
            }
            case 0x05:
                return new MmtLocation(type, Url: Encoding.UTF8.GetString(r.Bytes(r.U8())));
            default:
                throw new FormatException($"location_type 0x{type:X2} is not defined");
        }
    }

    /// <summary>The table's bytes; asset ids in ISO's 32-bit-length form unless <paramref name="shortIds"/>.</summary>
    public byte[] ToBytes(bool shortIds = false)
    {
        var b = new List<byte> { (byte)(0xFC | (Mode & 3)) };
        var pkg = Encoding.UTF8.GetBytes(PackageId);
        b.Add((byte)pkg.Length);
        b.AddRange(pkg);
        b.AddRange([0, 0]);
        b.Add((byte)Assets.Count);
        foreach (var a in Assets)
        {
            b.Add((byte)a.IdentifierType);
            AddU32(b, a.IdScheme);
            var id = Encoding.UTF8.GetBytes(a.AssetId);
            if (shortIds)
                b.Add((byte)id.Length);
            else
                AddU32(b, (uint)id.Length);
            b.AddRange(id);
            b.AddRange(Encoding.ASCII.GetBytes(a.AssetType.PadRight(4)[..4]));
            b.Add(0xFE);
            b.Add((byte)a.Locations.Count);
            foreach (var l in a.Locations)
            {
                b.Add((byte)l.Type);
                switch (l.Type)
                {
                    case 0x00:
                        AddU16(b, l.PacketId ?? 0);
                        break;
                    case 0x01:
                        b.AddRange(IPAddress.Parse(l.Source ?? "0.0.0.0").GetAddressBytes());
                        b.AddRange(IPAddress.Parse(l.Destination ?? "0.0.0.0").GetAddressBytes());
                        AddU16(b, l.Port ?? 0);
                        AddU16(b, l.PacketId ?? 0);
                        break;
                    case 0x05:
                        var url = Encoding.UTF8.GetBytes(l.Url ?? "");
                        b.Add((byte)url.Length);
                        b.AddRange(url);
                        break;
                    default:
                        throw new NotSupportedException($"location_type {l.Type} is not written");
                }
            }
            AddU16(b, 0);
        }
        var table = new List<byte> { (byte)TableId, (byte)Version, (byte)(b.Count >> 8), (byte)b.Count };
        table.AddRange(b);
        return [.. table];
    }

    private static void AddU16(List<byte> b, int v) => b.AddRange([(byte)(v >> 8), (byte)v]);

    private static void AddU32(List<byte> b, uint v) => b.AddRange([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    /// <summary>An id as text if it is printable, otherwise as hex.</summary>
    internal static string Text(ReadOnlySpan<byte> id)
    {
        foreach (byte c in id)
        {
            if (c is < 0x20 or > 0x7E)
                return "0x" + Convert.ToHexString(id);
        }
        return Encoding.ASCII.GetString(id);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Remaining => _data.Length - _position;

        public ReadOnlySpan<byte> Bytes(int n)
        {
            if (n < 0 || n > Remaining)
                throw new FormatException("MP table ends early");
            var s = _data.Slice(_position, n);
            _position += n;
            return s;
        }

        public int U8() => Bytes(1)[0];

        public int U16() => BinaryPrimitives.ReadUInt16BigEndian(Bytes(2));

        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Bytes(4));
    }
}

/// <summary>An mmt_atsc3_message() payload (A/331 §7.2.3.1, Table 7.9).</summary>
public sealed record Ma3Content(int ServiceId, int ContentType, int ContentVersion, int Compression, string? Uri, byte[] Content)
{
    public const int Usbd = 0x0001, Mpd = 0x0002, Held = 0x0003, Aei = 0x0004, VideoStreamProperties = 0x0005,
        Staggercast = 0x0006, InbandEvent = 0x0007, CaptionAsset = 0x0008, AudioStreamProperties = 0x0009,
        Dwd = 0x000A, Rsat = 0x000B, SecurityProperties = 0x000C;

    /// <summary>atsc3_message_content_compression (Table 7.11).</summary>
    public const int Uncompressed = 0x01, Gzip = 0x02;

    /// <summary>The content's name (Table 7.10).</summary>
    public string Name => ContentType switch
    {
        Usbd => "USBD",
        Mpd => "MPD",
        Held => "HELD",
        Aei => "AEI",
        VideoStreamProperties => "video stream properties",
        Staggercast => "staggercast",
        InbandEvent => "inband event",
        CaptionAsset => "caption asset",
        AudioStreamProperties => "audio stream properties",
        Dwd => "DWD",
        Rsat => "RSAT",
        SecurityProperties => "security properties",
        _ => $"content type 0x{ContentType:X4}",
    };

    /// <summary>XML documents, as opposed to binary descriptors.</summary>
    public bool IsXml => ContentType is Usbd or Mpd or Held or Aei or Dwd or Rsat;

    /// <summary>The content as text, inflated if gzip'd.</summary>
    public string Text() => Compression switch
    {
        Uncompressed => Encoding.UTF8.GetString(Content),
        Gzip => LlsTable.Gunzip(Content),
        _ => throw new FormatException($"{Name}: compression 0x{Compression:X2} is not one A/331 allows"),
    };

    public static Ma3Content Parse(ReadOnlySpan<byte> p)
    {
        if (p.Length < 11)
            throw new FormatException("MA3 message: too short");
        int uriLength = p[6];
        if (7 + uriLength + 4 > p.Length)
            throw new FormatException("MA3 message: URI runs past the end");
        string? uri = uriLength > 0 ? Encoding.UTF8.GetString(p.Slice(7, uriLength)) : null;
        int position = 7 + uriLength;
        uint length = BinaryPrimitives.ReadUInt32BigEndian(p[position..]);
        position += 4;
        if (length > (uint)(p.Length - position))
            throw new FormatException("MA3 message: content runs past the end");
        return new Ma3Content(BinaryPrimitives.ReadUInt16BigEndian(p), BinaryPrimitives.ReadUInt16BigEndian(p[2..]), p[4], p[5], uri,
            p.Slice(position, (int)length).ToArray());
    }

    public MmtMessage ToMessage(int version)
    {
        var uri = Encoding.UTF8.GetBytes(Uri ?? "");
        var b = new byte[11 + uri.Length + Content.Length];
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)ServiceId);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)ContentType);
        b[4] = (byte)ContentVersion;
        b[5] = (byte)Compression;
        b[6] = (byte)uri.Length;
        uri.CopyTo(b, 7);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(7 + uri.Length), (uint)Content.Length);
        Content.CopyTo(b, 11 + uri.Length);
        return new MmtMessage(MmtMessage.Ma3Message, version, b);
    }

    /// <summary>An MA3 message carrying a text document, gzip'd if asked.</summary>
    public static Ma3Content FromText(int serviceId, int contentType, int version, string text, string? uri = null, bool gzip = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (gzip)
        {
            using var output = new MemoryStream();
            using (var z = new GZipStream(output, CompressionLevel.Optimal))
                z.Write(bytes);
            bytes = output.ToArray();
        }
        return new Ma3Content(serviceId, contentType, version, gzip ? Gzip : Uncompressed, uri, bytes);
    }
}

/// <summary>What the MMTP signalling of one Service has said so far.</summary>
public sealed record MmtServiceSignaling(ServiceSignaling Signaling, MmtPackageTable? Mpt,
    IReadOnlyList<Ma3Content> Contents, bool Signed)
{
    /// <summary>A security properties descriptor was sent (A/331 §7.2.4.2.1.1: the Service uses DRM).</summary>
    public bool SecurityProperties => Contents.Any(c => c.ContentType == Ma3Content.SecurityProperties);

    public bool Protected => Signaling.Protected || SecurityProperties;
}

/// <summary>One update of a Service's MMTP signalling, and whether it changed what was known.</summary>
public sealed record MmtSlsReception(SltService Service, SlsBootstrap Session, MmtServiceSignaling State, string Trigger, bool Changed);

/// <summary>
/// Stage 4 for Services the SLT lists as delivered by MMTP (A/331 §7.2): signalling messages in
/// MMTP packets of type 0x02 to the Service's SLS session are put back together and read: MPT
/// messages (on their own or in PA messages) give the package's assets and where they are, and
/// mmt_atsc3_message()s carry the USBD, MPD, HELD and the rest. Signed messages are opened and
/// their signature not checked. Only signalling is read: MPU (media) packets are never opened,
/// and protected (A3SA/DRM) content is reported as protected, never decrypted.
/// </summary>
public sealed class MmtSlsReceiver
{
    private readonly Dictionary<(string Destination, int Port), List<SltService>> _sessions = [];
    private readonly MmtpMessageAssembler _assembler = new();
    private readonly Dictionary<int, State> _states = [];
    private readonly Dictionary<string, Dictionary<string, MmtPackageTable>> _mpts = [];

    public int Packets { get; private set; }
    public int BadPackets { get; private set; }
    public int MediaPackets { get; private set; }
    public int Messages { get; private set; }
    public int BadMessages { get; private set; }

    /// <summary>Packets of an MMTP header version other than 0, which are not read.</summary>
    public int OtherVersionPackets { get; private set; }

    public int DroppedMessages => _assembler.Dropped;

    /// <summary>The MMTP SLS sessions of the last SLT, destination address and port.</summary>
    public IEnumerable<(string Destination, int Port)> Sessions => _sessions.Keys;

    public void Reset()
    {
        _assembler.Reset();
    }

    /// <summary>Takes the Services of a new SLT.</summary>
    public void Services(ServiceListTable slt)
    {
        _sessions.Clear();
        foreach (var s in slt.Services)
        {
            if (s.Signaling is not { Protocol: 2 } sls)
                continue;
            var key = (sls.DestinationIpAddress, sls.DestinationUdpPort);
            if (!_sessions.TryGetValue(key, out var list))
                _sessions[key] = list = [];
            list.Add(s);
        }
    }

    /// <summary>Takes a datagram from any PLP; returns the updates of Service signalling it completes.</summary>
    public List<MmtSlsReception> Push(UdpDatagram datagram)
    {
        var output = new List<MmtSlsReception>();
        var key = (datagram.Destination.ToString(), datagram.DestinationPort);
        if (!_sessions.TryGetValue(key, out var services))
            return output;
        services = services.Where(s => s.Signaling!.SourceIpAddress is null || s.Signaling.SourceIpAddress == datagram.Source.ToString()).ToList();
        if (services.Count == 0)
            return output;
        if (!MmtpPacket.TryParse(datagram.Payload, out var packet, out int version))
        {
            if (version is > 0)
                OtherVersionPackets++;
            else
                BadPackets++;
            return output;
        }
        Packets++;
        if (packet.PayloadType != MmtpPacket.SignalingPayload)
        {
            MediaPackets++; // media: never opened
            return output;
        }
        if (!MmtpSignalingPayload.TryParse(packet.Payload, out var payload))
        {
            BadPackets++;
            return output;
        }
        string session = $"{key.Item1}:{key.Item2}";
        foreach (var bytes in _assembler.Push(session, packet, payload))
        {
            if (!MmtMessage.TryParse(bytes, out var message, out _))
            {
                BadMessages++;
                continue;
            }
            Messages++;
            Handle(session, services, message, signed: false, output);
        }
        return output;
    }

    private void Handle(string session, List<SltService> services, MmtMessage message, bool signed, List<MmtSlsReception> output)
    {
        try
        {
            if (message.MessageId == MmtMessage.SignedMessage)
            {
                if (signed)
                    throw new FormatException("a signed message inside a signed message");
                Handle(session, services, message.Unsign().Instance, signed: true, output);
            }
            else if (message.MessageId == MmtMessage.PaMessage)
            {
                foreach (var (id, _, table) in message.PaTables())
                {
                    if (MmtPackageTable.IsMpt(id))
                        Mpt(session, services, MmtPackageTable.Parse(table), signed, output);
                }
            }
            else if (MmtMessage.IsMpt(message.MessageId))
            {
                if (message.Payload.Length == 0 || !MmtPackageTable.IsMpt(message.Payload[0]))
                    throw new FormatException("MPT message without an MP table where B60 puts one");
                Mpt(session, services, MmtPackageTable.Parse(message.Payload), signed, output);
            }
            else if (message.MessageId == MmtMessage.Ma3Message)
            {
                Ma3(session, services, Ma3Content.Parse(message.Payload), signed, output);
            }
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or ArgumentException)
        {
            BadMessages++;
        }
    }

    private void Mpt(string session, List<SltService> services, MmtPackageTable mpt, bool signed, List<MmtSlsReception> output)
    {
        if (!_mpts.TryGetValue(session, out var tables))
            _mpts[session] = tables = [];
        tables[mpt.PackageId] = mpt;
        foreach (var s in services)
        {
            var state = StateOf(s);
            var match = Match(state, services, tables);
            if (match is null || (state.Mpt is { } old && old.Version == match.Version && old.PackageId == match.PackageId && old.Assets.Count == match.Assets.Count))
            {
                if (match is not null)
                    output.Add(Reception(s, state, signed, $"MPT version {mpt.Version}", changed: false));
                continue;
            }
            state.Mpt = match;
            output.Add(Reception(s, state, signed, $"MPT version {mpt.Version}", changed: true));
        }
    }

    private void Ma3(string session, List<SltService> services, Ma3Content content, bool signed, List<MmtSlsReception> output)
    {
        var service = services.FirstOrDefault(s => s.ServiceId == content.ServiceId);
        if (service is null)
            return; // another Service sharing the session, not in this SLT
        var state = StateOf(service);
        var key = (content.ContentType, content.Uri ?? "");
        bool changed = !state.Contents.TryGetValue(key, out var old) || old.ContentVersion != content.ContentVersion
            || !old.Content.AsSpan().SequenceEqual(content.Content);
        state.Contents[key] = content;
        if (changed)
        {
            state.Signaling = null;
            if (content.ContentType == Ma3Content.Usbd && _mpts.TryGetValue(session, out var tables))
                state.Mpt = Match(state, services, tables) ?? state.Mpt;
        }
        output.Add(Reception(service, state, signed, $"{content.Name} version {content.ContentVersion}", changed));
    }

    /// <summary>The MP table of a Service: the one its USBD names, or the only one when the session carries one Service.</summary>
    private MmtPackageTable? Match(State state, List<SltService> services, Dictionary<string, MmtPackageTable> tables)
    {
        string? wanted = Read(state).Usbd?.MmtPackageId;
        if (wanted is not null)
            return tables.TryGetValue(wanted, out var t) ? t : tables.Values.FirstOrDefault(x => x.PackageId.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        return services.Count == 1 && tables.Count == 1 ? tables.Values.First() : null;
    }

    private State StateOf(SltService s)
    {
        if (!_states.TryGetValue(s.ServiceId, out var state))
            _states[s.ServiceId] = state = new State();
        return state;
    }

    private static ServiceSignaling Read(State state)
    {
        if (state.Signaling is { } cached)
            return cached;
        var fragments = new List<SlsFragment>();
        var errors = new List<string>();
        foreach (var c in state.Contents.Values.Where(c => c.IsXml).OrderBy(c => c.ContentType))
        {
            try
            {
                fragments.Add(new SlsFragment(c.Name, c.Uri, c.Text()));
            }
            catch (Exception e) when (e is FormatException or InvalidDataException)
            {
                errors.Add($"{c.Name}: {e.Message}");
            }
        }
        return state.Signaling = ServiceSignaling.Read(fragments, errors);
    }

    private static MmtSlsReception Reception(SltService service, State state, bool signed, string trigger, bool changed)
    {
        state.Signed |= signed;
        var contents = state.Contents.Values.OrderBy(c => c.ContentType).ThenBy(c => c.Uri, StringComparer.Ordinal).ToList();
        return new MmtSlsReception(service, service.Signaling!, new MmtServiceSignaling(Read(state), state.Mpt, contents, state.Signed), trigger, changed);
    }

    private sealed class State
    {
        public Dictionary<(int Type, string Uri), Ma3Content> Contents { get; } = [];
        public MmtPackageTable? Mpt { get; set; }
        public ServiceSignaling? Signaling { get; set; }
        public bool Signed { get; set; }
    }

    /// <summary>The message the channel list would show for a Service's MMTP signalling.</summary>
    public static DecodedMessage ToMessage(MmtSlsReception r, DateTimeOffset time, double frequencyHz, string source)
    {
        var inv = CultureInfo.InvariantCulture;
        var s = r.Service;
        var st = r.State;
        var sig = st.Signaling;
        string name = sig.Usbd?.Names.FirstOrDefault().Name is { Length: > 0 } n ? n : s.ShortServiceName ?? s.CategoryName;
        string channel = (s.ChannelNumber is { } c ? c + " " : "") + name;
        var held = new List<string>();
        if (st.Mpt is { } mpt)
            held.Add($"MPT version {mpt.Version.ToString(inv)}{(mpt.Complete ? "" : $" (subset {(mpt.TableId - 0x11).ToString(inv)})")}");
        held.AddRange(st.Contents.Select(x => $"{x.Name} version {x.ContentVersion.ToString(inv)}" + (x.Compression == Ma3Content.Gzip ? " (gzip)" : "")));
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Service", $"{channel}, service id {s.ServiceId.ToString(inv)}, {s.CategoryName}"),
            new("SLS session", r.Session.ToString()),
            new("SLS messages", string.Join(", ", held) + (st.Signed ? "; signed (signature not checked)" : "")),
        };

        bool isProtected = s.Protected || st.Protected;
        if (isProtected)
            fields.Add(new("Protection", "protected (A3SA/DRM)" + (st.SecurityProperties ? ", security properties descriptor sent" : "")
                + ": its encrypted components are listed, never decrypted"));

        var parts = new List<string>();
        SlsReceiver.AddSignaling(fields, parts, sig, inv, s.ServiceId);

        if (st.Mpt is { } table)
        {
            fields.Add(new("MMT package", table.PackageId + (table.ShortAssetIds ? " (asset ids in B60's 8-bit-length form)" : "")));
            int i = 0;
            foreach (var a in table.Assets)
            {
                string codec = SlsReceiver.Codec(a.AssetType);
                var component = sig.Usbd?.Components?.FirstOrDefault(x => x.Id == a.AssetId);
                var bits = new List<string> { a.AssetType + (codec != a.AssetType ? $" ({codec})" : "") };
                bits.AddRange(a.Locations.Select(l => l.ToString()));
                bits.Add("asset id " + a.AssetId);
                if (component?.Protected == true)
                    bits.Add("PROTECTED, not decrypted");
                fields.Add(new($"Asset {(++i).ToString(inv)}", string.Join(", ", bits)));
            }
            if (sig.Mpd is null && sig.Usbd?.Components is not { Count: > 0 })
                parts.AddRange(table.Assets.Select(a => SlsReceiver.Codec(a.AssetType)));
        }

        foreach (var x in st.Contents.Where(x => !x.IsXml))
            fields.Add(new("Also", $"{x.Name} descriptor ({x.Content.Length.ToString(inv)} bytes)"));

        string summary = $"ATSC 3.0 SLS (MMTP), {channel}: " + (parts.Count > 0 ? string.Join("; ", parts) : string.Join(", ", held))
            + (isProtected ? " (protected)" : "");
        var raw = string.Join("\n", st.Contents.Where(x => x.IsXml).Select(x =>
        {
            try { return x.Text(); }
            catch (Exception e) when (e is FormatException or InvalidDataException) { return ""; }
        }));
        if (raw.Length > 8000)
            raw = raw[..8000] + "…";
        return new DecodedMessage(Atsc3DecoderMode.ModeId, time, frequencyHz, source, summary, fields, raw, null);
    }
}
