using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// One ROUTE packet (A/331 Annex A.3.5, A.3.6, A.3.8): the LCT header of RFC 5651, its header
/// extensions (EXT_TOL of A/331 and ALC's EXT_FTI give the object's transfer length), the 32-bit
/// start_offset FEC Payload ID of a source flow, and a slice of the delivery object.
/// </summary>
public sealed record LctPacket(int Codepoint, long Tsi, long Toi, bool CloseSession, bool CloseObject,
    long? TransferLength, long StartOffset, byte[] Payload)
{
    /// <summary>EXT_FTI (ALC, RFC 5775): the FEC object transmission information, transfer length first.</summary>
    public const int ExtFti = 64;

    /// <summary>EXT_TOL, 48-bit (A/331 Figure A.3.7).</summary>
    public const int ExtTol48 = 67;

    /// <summary>EXT_TOL, 24-bit (A/331 Figure A.3.6).</summary>
    public const int ExtTol24 = 194;

    /// <summary>Codepoint 3: a multipart/related package (A/331 Table A.3.6).</summary>
    public const int UnsignedPackage = 3;

    /// <summary>Codepoint 4: a multipart/signed package.</summary>
    public const int SignedPackage = 4;

    public static bool TryParse(ReadOnlySpan<byte> d, out LctPacket packet)
    {
        packet = null!;
        if (d.Length < 4 || d[0] >> 4 != 1)
            return false; // LCT version 1 only
        int c = (d[0] >> 2) & 3;
        int s = d[1] >> 7, o = (d[1] >> 5) & 3, h = (d[1] >> 4) & 1;
        bool closeSession = (d[1] & 2) != 0, closeObject = (d[1] & 1) != 0;
        int headerLength = d[2] * 4;
        if (headerLength < 4 || headerLength > d.Length)
            return false;
        int position = 4 + (4 * (c + 1));
        int tsiLength = (4 * s) + (2 * h), toiLength = (4 * o) + (2 * h);
        if (toiLength > 8 || position + tsiLength + toiLength > headerLength)
            return false;
        long tsi = ReadUnsigned(d.Slice(position, tsiLength));
        position += tsiLength;
        long toi = ReadUnsigned(d.Slice(position, toiLength));
        position += toiLength;

        long? transferLength = null;
        while (position < headerLength)
        {
            int het = d[position];
            int length;
            if (het >= 128)
                length = 4;
            else
            {
                if (position + 1 >= headerLength)
                    return false;
                length = d[position + 1] * 4;
                if (length == 0)
                    return false;
            }
            if (position + length > headerLength)
                return false;
            var extension = d.Slice(position, length);
            if (het == ExtTol24)
                transferLength = (extension[1] << 16) | (extension[2] << 8) | extension[3];
            else if (het is ExtTol48 or ExtFti && length >= 8 && (het == ExtTol48 || transferLength is null))
                transferLength = ReadUnsigned(extension.Slice(2, 6));
            position += length;
        }

        long start = 0;
        byte[] payload = [];
        if (d.Length > headerLength)
        {
            if (d.Length < headerLength + 4)
                return false;
            start = BinaryPrimitives.ReadUInt32BigEndian(d[headerLength..]);
            payload = d[(headerLength + 4)..].ToArray();
        }
        packet = new LctPacket(d[3], tsi, toi, closeSession, closeObject, transferLength, start, payload);
        return true;
    }

    /// <summary>A ROUTE source packet as A/331 constrains it: no CCI, 32-bit TSI and TOI, EXT_TOL.</summary>
    public static byte[] Build(int codepoint, long tsi, long toi, long startOffset, ReadOnlySpan<byte> payload,
        long transferLength, bool closeObject)
    {
        bool small = transferLength < 1 << 24;
        int extension = small ? 4 : 8;
        int headerLength = 16 + extension;
        var bytes = new byte[headerLength + 4 + payload.Length];
        bytes[0] = 0x12;                                   // V = 1, C = 0, PSI = 10
        bytes[1] = (byte)(0x80 | 0x20 | (closeObject ? 1 : 0)); // S = 1, O = 01, H = 0
        bytes[2] = (byte)(headerLength / 4);
        bytes[3] = (byte)codepoint;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), (uint)tsi);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12), (uint)toi);
        if (small)
        {
            bytes[16] = ExtTol24;
            bytes[17] = (byte)(transferLength >> 16);
            bytes[18] = (byte)(transferLength >> 8);
            bytes[19] = (byte)transferLength;
        }
        else
        {
            bytes[16] = ExtTol48;
            bytes[17] = 2;
            for (int i = 0; i < 6; i++)
                bytes[18 + i] = (byte)(transferLength >> (8 * (5 - i)));
        }
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(headerLength), (uint)startOffset);
        payload.CopyTo(bytes.AsSpan(headerLength + 4));
        return bytes;
    }

    /// <summary>A delivery object cut into ROUTE packets of at most <paramref name="chunk"/> payload bytes.</summary>
    public static List<byte[]> Split(int codepoint, long tsi, long toi, ReadOnlySpan<byte> obj, int chunk = 1400)
    {
        var packets = new List<byte[]>();
        for (int offset = 0; offset < obj.Length; offset += chunk)
        {
            int n = Math.Min(chunk, obj.Length - offset);
            packets.Add(Build(codepoint, tsi, toi, offset, obj.Slice(offset, n), obj.Length, offset + n >= obj.Length));
        }
        return packets;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        foreach (byte b in bytes)
            value = (value << 8) | b;
        return value;
    }
}

/// <summary>
/// Puts ROUTE delivery objects back together from their packets (A/331 Annex A.3.10): by session,
/// TSI and TOI, from each packet's start_offset, until the transfer length is covered (or, with no
/// length given, the object is closed and has no holes).
/// </summary>
public sealed class RouteObjectAssembler
{
    private sealed class Pending
    {
        public long? Length;
        public bool Closed;
        public long Touched;
        public long Bytes;
        public readonly SortedDictionary<long, byte[]> Parts = [];
    }

    private readonly Dictionary<(string Session, long Tsi, long Toi), Pending> _pending = [];
    private long _clock;

    /// <summary>Largest object put together; bigger ones are dropped.</summary>
    public int MaxObjectBytes { get; init; } = 4 << 20;

    /// <summary>Most objects in progress at once; the least recently touched goes first.</summary>
    public int MaxPending { get; init; } = 32;

    public int DroppedObjects { get; private set; }

    public void Reset() => _pending.Clear();

    /// <summary>Takes one packet; returns the object it completes, if it does.</summary>
    public byte[]? Push(string session, LctPacket packet)
    {
        var key = (session, packet.Tsi, packet.Toi);
        if (!_pending.TryGetValue(key, out var p))
        {
            if (_pending.Count >= MaxPending)
            {
                var oldest = _pending.MinBy(e => e.Value.Touched).Key;
                _pending.Remove(oldest);
                DroppedObjects++;
            }
            _pending[key] = p = new Pending();
        }
        p.Touched = ++_clock;
        if (packet.TransferLength is long length)
            p.Length = length;
        p.Closed |= packet.CloseObject;
        if (packet.Payload.Length > 0 && !p.Parts.ContainsKey(packet.StartOffset))
        {
            p.Parts[packet.StartOffset] = packet.Payload;
            p.Bytes += packet.Payload.Length;
        }
        if (p.Bytes > MaxObjectBytes * 2L || p.Length > MaxObjectBytes || packet.StartOffset + packet.Payload.Length > MaxObjectBytes)
        {
            _pending.Remove(key);
            DroppedObjects++;
            return null;
        }

        // Contiguous from 0?
        long covered = 0;
        foreach (var (start, bytes) in p.Parts)
        {
            if (start > covered)
                break;
            covered = Math.Max(covered, start + bytes.Length);
        }
        long? total = p.Length ?? (p.Closed ? p.Parts.Max(e => e.Key + e.Value.Length) : null);
        if (total is not long size || covered < size)
            return null;

        var obj = new byte[size];
        foreach (var (start, bytes) in p.Parts)
        {
            if (start >= size)
                continue;
            int n = (int)Math.Min(bytes.Length, size - start);
            bytes.AsSpan(0, n).CopyTo(obj.AsSpan((int)start));
        }
        _pending.Remove(key);
        return obj;
    }
}

/// <summary>One item of the MBMS metadata envelope (3GPP TS 26.346 §11.1.3).</summary>
public sealed record SlsEnvelopeItem(string MetadataUri, int Version, string? ContentType, DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil);

/// <summary>One fragment of an SLS package: its media type, Content-Location and text.</summary>
public sealed record SlsFragment(string ContentType, string? Location, string Text);

/// <summary>
/// A package of Service Layer Signalling fragments (A/331 §7.1.6, Annex C): a multipart/related
/// container (RFC 2387), possibly gzip'd and possibly inside multipart/signed, whose first part is
/// the metadata envelope. The TOI says which fragments it holds and their version.
/// </summary>
public sealed record SlsPackage(long Toi, IReadOnlyList<SlsEnvelopeItem> Envelope, IReadOnlyList<SlsFragment> Fragments)
{
    public const string EnvelopeType = "application/mbms-envelope+xml";
    public const string EnvelopeNamespace = "urn:3gpp:metadata:2005:MBMS:envelope";
    public const int MaxBytes = 4 << 20;

    /// <summary>Signed (multipart/signed): the signature is passed over unchecked.</summary>
    public bool Signed { get; init; }

    public string? Error { get; init; }

    public bool Gzip => (Toi & 0x80000000) != 0;
    public int Version => (int)(Toi & 0xFF);
    public bool HasUsbd => (Toi & (1 << 16)) != 0;
    public bool HasStsid => (Toi & (1 << 17)) != 0;
    public bool HasMpd => (Toi & (1 << 18)) != 0;
    public bool HasApd => (Toi & (1 << 19)) != 0;
    public bool HasHeld => (Toi & (1 << 22)) != 0;
    public bool HasDwd => (Toi & (1 << 23)) != 0;
    public bool HasRsat => (Toi & (1 << 24)) != 0;

    /// <summary>The fragments the TOI announces (Annex C, Figure C.1).</summary>
    public string Contents
    {
        get
        {
            var names = new List<string>();
            if (HasUsbd) names.Add("USBD");
            if (HasStsid) names.Add("S-TSID");
            if (HasMpd) names.Add("MPD");
            if (HasApd) names.Add("APD");
            if (HasHeld) names.Add("HELD");
            if (HasDwd) names.Add("DWD");
            if (HasRsat) names.Add("RSAT");
            return names.Count == 0 ? "none named" : string.Join(", ", names);
        }
    }

    /// <summary>The TOI of a package (Annex C).</summary>
    public static long ToiFor(bool gzip, bool usbd, bool stsid, bool mpd, bool held, int version, bool apd = false, bool dwd = false, bool rsat = false) =>
        (gzip ? 0x80000000L : 0) | (usbd ? 1L << 16 : 0) | (stsid ? 1L << 17 : 0) | (mpd ? 1L << 18 : 0) | (apd ? 1L << 19 : 0)
        | (held ? 1L << 22 : 0) | (dwd ? 1L << 23 : 0) | (rsat ? 1L << 24 : 0) | (uint)(version & 0xFF);

    public static SlsPackage Parse(long toi, ReadOnlySpan<byte> obj)
    {
        var empty = new SlsPackage(toi, [], []);
        byte[] bytes;
        try
        {
            bytes = (toi & 0x80000000) != 0 || (obj.Length >= 2 && obj[0] == 0x1F && obj[1] == 0x8B) ? Gunzip(obj) : obj.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return empty with { Error = "gzip: " + e.Message };
        }

        string text = Encoding.UTF8.GetString(bytes);
        var (headers, body) = SplitHeaders(text, requireHeaders: false);
        string? type = Header(headers, "Content-Type");
        bool signed = false;
        if (type is not null && type.StartsWith("multipart/signed", StringComparison.OrdinalIgnoreCase))
        {
            // The first part is the signed multipart/related package, with its own headers.
            var outer = Parts(body, Parameter(type, "boundary"));
            if (outer.Count == 0)
                return empty with { Signed = true, Error = "multipart/signed with no parts" };
            (headers, body) = SplitHeaders(outer[0], requireHeaders: true);
            type = Header(headers, "Content-Type");
            signed = true;
        }
        string? boundary = type is null ? null : Parameter(type, "boundary");
        var parts = Parts(body, boundary);
        if (parts.Count == 0)
            return empty with { Signed = signed, Error = "not a multipart package" };

        var envelope = new List<SlsEnvelopeItem>();
        var fragments = new List<SlsFragment>();
        string? error = null;
        foreach (var part in parts)
        {
            var (h, content) = SplitHeaders(part, requireHeaders: true);
            string partType = (Header(h, "Content-Type") ?? "").Split(';')[0].Trim();
            string? location = Header(h, "Content-Location");
            if (string.Equals(Header(h, "Content-Transfer-Encoding"), "base64", StringComparison.OrdinalIgnoreCase))
            {
                try { content = Encoding.UTF8.GetString(Convert.FromBase64String(content)); }
                catch (FormatException) { error ??= "bad base64 part"; continue; }
            }
            if (partType.Equals(EnvelopeType, StringComparison.OrdinalIgnoreCase) || content.Contains("metadataEnvelope", StringComparison.Ordinal) && envelope.Count == 0 && fragments.Count == 0)
            {
                try { envelope.AddRange(ReadEnvelope(content)); }
                catch (Exception e) when (e is System.Xml.XmlException or FormatException) { error ??= "envelope: " + e.Message; }
                continue;
            }
            fragments.Add(new SlsFragment(partType, location, content));
        }
        return new SlsPackage(toi, envelope, fragments) { Signed = signed, Error = error };
    }

    /// <summary>A package as a sender makes it: envelope first, then each fragment; gzip'd when asked.</summary>
    public static byte[] Build(IReadOnlyList<SlsFragment> fragments, int version, bool gzip, string boundary = "atsc3-sls-boundary")
    {
        var sb = new StringBuilder();
        sb.Append("Content-Type: multipart/related; type=\"").Append(EnvelopeType).Append("\"; boundary=\"").Append(boundary).Append("\"\r\n\r\n");
        sb.Append("--").Append(boundary).Append("\r\nContent-Type: ").Append(EnvelopeType).Append("\r\nContent-Location: envelope.xml\r\n\r\n");
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n<metadataEnvelope xmlns=\"").Append(EnvelopeNamespace).Append("\">\r\n");
        foreach (var f in fragments)
            sb.Append("  <item metadataURI=\"").Append(f.Location).Append("\" version=\"").Append(version + 1).Append("\" contentType=\"").Append(f.ContentType).Append("\"/>\r\n");
        sb.Append("</metadataEnvelope>\r\n");
        foreach (var f in fragments)
        {
            sb.Append("--").Append(boundary).Append("\r\nContent-Type: ").Append(f.ContentType).Append("\r\nContent-Location: ").Append(f.Location).Append("\r\n\r\n");
            sb.Append(f.Text).Append("\r\n");
        }
        sb.Append("--").Append(boundary).Append("--\r\n");
        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        if (!gzip)
            return bytes;
        using var output = new MemoryStream();
        using (var z = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(bytes);
        return output.ToArray();
    }

    private static IEnumerable<SlsEnvelopeItem> ReadEnvelope(string xml)
    {
        var root = LlsTable.ParseXml(xml).Root!;
        foreach (var item in root.Children("item"))
        {
            yield return new SlsEnvelopeItem(item.Attr("metadataURI") ?? "", item.Int("version") ?? 0, item.Attr("contentType"),
                item.Time("validFrom"), item.Time("validUntil"));
        }
    }

    private static byte[] Gunzip(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int n;
        while ((n = gzip.Read(buffer)) > 0)
        {
            output.Write(buffer, 0, n);
            if (output.Length > MaxBytes)
                throw new InvalidDataException("inflates past " + MaxBytes + " bytes");
        }
        return output.ToArray();
    }

    /// <summary>MIME headers (folded lines joined) and the body after the blank line.</summary>
    private static (List<(string Name, string Value)> Headers, string Body) SplitHeaders(string text, bool requireHeaders)
    {
        var headers = new List<(string, string)>();
        int position = 0;
        // A package may start straight with its first boundary, no headers.
        if (!requireHeaders && text.StartsWith("--", StringComparison.Ordinal))
            return (headers, text);
        while (position < text.Length)
        {
            int lineStart = position;
            int end = text.IndexOf('\n', position);
            if (end < 0) end = text.Length;
            string line = text[position..end].TrimEnd('\r');
            position = end + 1;
            if (line.Length == 0)
                return (headers, text[Math.Min(position, text.Length)..]);
            if ((line[0] == ' ' || line[0] == '\t') && headers.Count > 0)
            {
                headers[^1] = (headers[^1].Item1, headers[^1].Item2 + " " + line.Trim());
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon <= 0)
                return requireHeaders ? (headers, text[lineStart..]) : ([], text);
            headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return (headers, "");
    }

    private static string? Header(List<(string Name, string Value)> headers, string name) =>
        headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? Parameter(string header, string name)
    {
        foreach (var piece in header.Split(';').Skip(1))
        {
            int eq = piece.IndexOf('=');
            if (eq > 0 && piece[..eq].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return piece[(eq + 1)..].Trim().Trim('"');
        }
        return null;
    }

    /// <summary>The body parts between boundaries (RFC 2046 §5.1.1); with no boundary given, the first delimiter line names it.</summary>
    private static List<string> Parts(string body, string? boundary)
    {
        var parts = new List<string>();
        if (boundary is null)
        {
            int first = body.IndexOf("--", StringComparison.Ordinal);
            if (first < 0) return parts;
            int eol = body.IndexOf('\n', first);
            if (eol < 0) return parts;
            boundary = body[(first + 2)..eol].TrimEnd('\r', ' ');
            if (boundary.Length == 0) return parts;
        }
        string delimiter = "--" + boundary;
        int start = body.StartsWith(delimiter, StringComparison.Ordinal) ? 0 : body.IndexOf("\n" + delimiter, StringComparison.Ordinal);
        if (start < 0) return parts;
        start = body.IndexOf('\n', start + (start == 0 ? 0 : 1));
        while (start >= 0 && start < body.Length)
        {
            int next = body.IndexOf("\n" + delimiter, start, StringComparison.Ordinal);
            if (next < 0)
                break;
            string part = body[(start + 1)..next];
            if (part.EndsWith('\r')) part = part[..^1];
            parts.Add(part);
            int after = next + 1 + delimiter.Length;
            if (after + 1 < body.Length + 1 && body.AsSpan(after).StartsWith("--"))
                break; // close delimiter
            start = body.IndexOf('\n', after);
        }
        return parts;
    }
}
