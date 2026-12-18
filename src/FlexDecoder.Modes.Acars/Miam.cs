using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace FlexDecoder.Modes.Acars;

/// <summary>MIAM (ARINC 841) ACARS convergence-function frame, named by its first character.</summary>
public enum MiamFrameType
{
    /// <summary>T: a whole MIAM core PDU in one ACARS message.</summary>
    SingleTransfer,

    /// <summary>F: file ID, size and validity of a transfer to follow in segments.</summary>
    FileTransferRequest,

    /// <summary>K: the receiver accepts a file transfer.</summary>
    FileTransferAccept,

    /// <summary>S: one segment of a file.</summary>
    FileSegment,

    /// <summary>A: a file transfer was stopped.</summary>
    FileTransferAbort,

    /// <summary>Y: stop sending segments for a while.</summary>
    Pause,

    /// <summary>X: carry on sending segments.</summary>
    Resume,
}

public enum MiamPduType
{
    Data = 0,
    Ack = 1,
    Aloha = 2,
    AlohaReply = 3,
}

/// <summary>A MIAM frame: its convergence-function fields and, where there is one, the core PDU.</summary>
/// <param name="Core">The core PDU: in a single transfer, or in a file whose segments have all arrived.</param>
/// <param name="FileComplete">For a file segment: <paramref name="Core"/> is the whole reassembled file.</param>
public sealed record MiamMessage(
    MiamFrameType Frame,
    MiamCorePdu? Core,
    int? FileId = null,
    int? SegmentId = null,
    int? FileSize = null,
    DateTime? CompleteUntil = null,
    int? SegmentSize = null,
    int? OnGroundTempoSeconds = null,
    int? InFlightTempoSeconds = null,
    int? AbortReason = null,
    bool FileComplete = false)
{
    public string FrameName => Frame switch
    {
        MiamFrameType.SingleTransfer => "Single Transfer",
        MiamFrameType.FileTransferRequest => "File Transfer Request",
        MiamFrameType.FileTransferAccept => "File Transfer Accept",
        MiamFrameType.FileSegment => "File Segment",
        MiamFrameType.FileTransferAbort => "File Transfer Abort",
        MiamFrameType.Pause => "File Transfer Pause",
        _ => "File Transfer Resume",
    };

    public string? AbortReasonText => AbortReason switch
    {
        null => null,
        0 => "File transfer request refused by receiver",
        1 => "File segment out of context",
        2 => "File transfer stopped by sender",
        3 => "File transfer stopped by receiver",
        4 => "File segment transmission failed",
        _ => "unknown",
    };

    /// <summary>File ID 0xFFF in a pause or resume means every file.</summary>
    public bool AllFiles => FileId == 0xFFF;
}

/// <summary>A MIAM core PDU (version 1 or 2): data, ack, aloha or aloha reply.</summary>
/// <param name="HeaderError">Why the header could not be read; the fields after it are then missing.</param>
/// <param name="BodyErrors">Problems with the body: truncated, decompression failed, CRC failed.</param>
/// <param name="Compression">Data: 0 none, 1 deflate. Aloha: bit mask of compressions supported (aloha) or selected (reply).</param>
/// <param name="AppType">0–2: ACARS label (+ sublabel, + MFI) in <paramref name="AppId"/>; others: non-ACARS application ID.</param>
/// <param name="Body">Data: the message, decompressed.</param>
public sealed record MiamCorePdu(
    int Version,
    MiamPduType? Type,
    string? HeaderError,
    IReadOnlyList<string> BodyErrors,
    int? PduLength = null,
    string? AircraftId = null,
    int? MessageNumber = null,
    bool? AckRequired = null,
    int? Compression = null,
    int? Encoding = null,
    int? AppType = null,
    string? AppId = null,
    byte[]? Body = null,
    int? AckMessageNumber = null,
    int? TransferResult = null,
    int? Networks = null)
{
    public string TypeName => Type switch
    {
        MiamPduType.Data => "Data",
        MiamPduType.Ack => "Ack",
        MiamPduType.Aloha => "Aloha",
        MiamPduType.AlohaReply => "Aloha Reply",
        _ => "unknown PDU",
    };

    /// <summary>The application is an ACARS one: its label, sublabel and MFI are in <see cref="AppId"/>.</summary>
    public bool IsAcars => AppType is 0 or 1 or 2;

    public string? AcarsLabel => IsAcars && AppId is { Length: >= 2 } id ? id[..2] : null;

    public string? AcarsSublabel => AppType is 1 or 2 && AppId is { Length: >= 4 } id ? id[2..4] : null;

    public string? AcarsMfi => AppType == 2 && AppId is { Length: >= 6 } id ? id[4..6] : null;

    /// <summary>The body as text when every character is printable (whatever the encoding field says), else null.</summary>
    public string? BodyText => Body is { } b && b.All(c => c is >= 0x20 and < 0x7F or (byte)'\r' or (byte)'\n' or (byte)'\t')
        ? System.Text.Encoding.ASCII.GetString(b)
        : null;

    public string? TransferResultText => TransferResult switch
    {
        null => null,
        0 => "ack",
        1 => "nack",
        2 => "time expiry",
        3 => "peer abort",
        4 => "local abort",
        5 when Version == 2 => "MIAM version not supported",
        _ => $"unknown ({TransferResult})",
    };

    public string? CompressionText => Type is MiamPduType.Data
        ? Compression switch { 0 => "none", 1 => "deflate", _ => $"unknown ({Compression})" }
        : null;

    public string? EncodingText => Encoding switch { null => null, 0 => "ISO #5", 1 => "binary", _ => $"unknown ({Encoding})" };

    /// <summary>Aloha / reply: the networks in the bit mask.</summary>
    public IEnumerable<string> NetworkNames => Bits(Networks, ["ACARS", "IP Middleware", "TCP/IP", "Satcom Data 3", "UDP"]);

    /// <summary>Aloha / reply: the compressions in the bit mask.</summary>
    public IEnumerable<string> CompressionNames => Bits(Compression, ["deflate"]);

    private static IEnumerable<string> Bits(int? mask, string[] names)
    {
        for (var i = 0; i < 8; i++)
        {
            if (((mask ?? 0) >> i & 1) != 0)
            {
                yield return i < names.Length ? names[i] : $"unknown ({1 << i})";
            }
        }
    }
}

/// <summary>
/// Decodes MIAM (ARINC 841), sent on ACARS labels MA and H1, following libacars: the convergence
/// frame, then the core PDU (header and body in base85, the body optionally deflated, with a
/// CRC-32 in version 1 and a CRC-16 in version 2).
/// </summary>
public static class Miam
{
    /// <summary>ACARS labels that may carry MIAM.</summary>
    public static bool IsMiamLabel(string label) => label is "MA" or "H1";

    /// <summary>
    /// The MIAM frame in ACARS text (after any H1 sublabel and MFI), or null if it is not one.
    /// For a file segment, give the whole file (all segments joined) as <paramref name="reassembledFile"/>
    /// to decode its core PDU; a lone segment is only a piece of one.
    /// </summary>
    public static MiamMessage? Parse(string text, string? reassembledFile = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var body = text[1..];
        var line = body.TrimEnd('\r', '\n');
        switch (text[0])
        {
            case 'T':
                return Core(body) is { } core ? new MiamMessage(MiamFrameType.SingleTransfer, core) : null;

            case 'F':
                if (line.Length != 21 || Number(line, 0, 3) is not { } fid || Number(line, 3, 6) is not { } size
                    || Timestamp(line[9..]) is not { } until)
                {
                    return null;
                }

                return new MiamMessage(MiamFrameType.FileTransferRequest, null, FileId: fid, FileSize: size, CompleteUntil: until);

            case 'K':
                if (line.Length != 10 || Number(line, 0, 3) is not { } kid || !Uri.IsHexDigit(line[3])
                    || char.IsLower(line[3]) || Number(line, 4, 3) is not { } kGround || Number(line, 7, 3) is not { } kFlight)
                {
                    return null;
                }

                return new MiamMessage(MiamFrameType.FileTransferAccept, null, FileId: kid,
                    SegmentSize: Convert.ToInt32(line[3].ToString(), 16), OnGroundTempoSeconds: kGround, InFlightTempoSeconds: kFlight);

            case 'S':
                if (Number(body, 0, 3) is not { } sid || Number(body, 3, 3) is not { } segment)
                {
                    return null;
                }

                return reassembledFile is not null
                    ? new MiamMessage(MiamFrameType.FileSegment, Core(reassembledFile), FileId: sid, SegmentId: segment, FileComplete: true)
                    : new MiamMessage(MiamFrameType.FileSegment, null, FileId: sid, SegmentId: segment);

            case 'A':
                if (line.Length != 4 || Number(line, 0, 3) is not { } aid || line[3] is < '0' or > '9')
                {
                    return null;
                }

                return new MiamMessage(MiamFrameType.FileTransferAbort, null, FileId: aid, AbortReason: line[3] - '0');

            case 'Y':
                return line.Length == 3 && FileIdOrAll(line) is { } yid
                    ? new MiamMessage(MiamFrameType.Pause, null, FileId: yid)
                    : null;

            case 'X':
                if (line.Length != 9 || FileIdOrAll(line) is not { } xid || Number(line, 3, 3) is not { } xGround
                    || Number(line, 6, 3) is not { } xFlight)
                {
                    return null;
                }

                return new MiamMessage(MiamFrameType.Resume, null, FileId: xid, OnGroundTempoSeconds: xGround, InFlightTempoSeconds: xFlight);

            default:
                return null;
        }
    }

    /// <summary>A file segment's own data: the text after its file and segment numbers.</summary>
    public static string SegmentData(string text) => text.Length > 7 ? text[7..] : "";

    /// <summary>
    /// A core PDU: body padding count (0–3, '-' for a body not in base85, '.' for none), header
    /// padding count, base85 header, '|', body. Null if the text is not one.
    /// </summary>
    public static MiamCorePdu? Core(string text)
    {
        if (text.Length < 3)
        {
            return null;
        }

        var bodyPad = text[0];
        var headerPad = text[1];
        if (bodyPad is not ((>= '0' and <= '3') or '-' or '.') || headerPad is < '0' or > '3')
        {
            return null;
        }

        var delimiter = text.IndexOf('|', 2);
        if (delimiter <= 2)
        {
            return null;
        }

        var header = Base85(text.AsSpan(2, delimiter - 2));
        var hpad = headerPad - '0';
        if (header.Length < hpad || header.Length == 0)
        {
            return null;
        }

        header = header[..^hpad];
        byte[] body = [];
        var bodyText = text[(delimiter + 1)..].TrimEnd('\r', '\n');
        if (bodyText.Length > 0)
        {
            if (bodyPad is >= '0' and <= '3')
            {
                body = Base85(bodyText);
                var bpad = bodyPad - '0';
                body = body.Length >= bpad ? body[..^bpad] : body;
            }
            else if (bodyPad == '-')
            {
                body = System.Text.Encoding.ASCII.GetBytes(bodyText);
            }
        }

        if (header.Length == 0)
        {
            return null;
        }

        var version = header[0] & 0xF;
        var type = (header[0] >> 4) & 0xF;
        if (version is not (1 or 2))
        {
            return new MiamCorePdu(version, null, $"Unsupported MIAM version {version}", []);
        }

        if (type > 3)
        {
            return new MiamCorePdu(version, null, $"Unknown PDU type {type}", []);
        }

        return (MiamPduType)type switch
        {
            MiamPduType.Data => version == 1 ? DataV1(header, body) : DataV2(header, body),
            MiamPduType.Ack => version == 1 ? AckV1(header) : AckV2(header),
            var t => Aloha(version, t, header),
        };
    }

    /// <summary>
    /// Base85 as MIAM uses it: groups of five characters from '!' make four octets, big-endian;
    /// 'z' is four zero octets. An incomplete group at the end is dropped, as libacars does.
    /// </summary>
    internal static byte[] Base85(ReadOnlySpan<char> s)
    {
        var output = new List<byte>(s.Length * 4 / 5 + 4);
        var i = 0;
        while (i < s.Length)
        {
            uint v = 0;
            if (s[i] == 'z')
            {
                i++;
            }
            else if (s.Length - i >= 5)
            {
                for (var k = 0; k < 5; k++, i++)
                {
                    v = unchecked(v * 85 + (uint)(s[i] - 0x21));
                }
            }
            else
            {
                break;
            }

            output.Add((byte)(v >> 24));
            output.Add((byte)(v >> 16));
            output.Add((byte)(v >> 8));
            output.Add((byte)v);
        }

        return [.. output];
    }

    private static MiamCorePdu DataV1(byte[] h, byte[] body)
    {
        if (h.Length < 20)
        {
            return new MiamCorePdu(1, MiamPduType.Data, "Header truncated", []);
        }

        var length = (h[1] << 16) | (h[2] << 8) | h[3];
        var aircraft = Ascii(h, 4, 7);
        var (number, ack, compression, encoding, appType) = DataFields(h, 11);
        if (AppIdLength(appType, 1) is not { } idLength)
        {
            return new MiamCorePdu(1, MiamPduType.Data, $"Unknown application type {appType}", [], length, aircraft, number, ack, compression, encoding, appType);
        }

        if (h.Length < 14 + idLength + 4)
        {
            return new MiamCorePdu(1, MiamPduType.Data, "Header truncated", [], length, aircraft, number, ack, compression, encoding, appType);
        }

        var appId = Ascii(h, 14, idLength);
        var crc = (uint)((h[14 + idLength] << 24) | (h[15 + idLength] << 16) | (h[16 + idLength] << 8) | h[17 + idLength]);
        var errors = new List<string>();
        if (length > h.Length + body.Length)
        {
            errors.Add("Message truncated");
        }

        var data = Body(body, compression, errors);
        if (data is not null && ~Crc32Arinc665(data) != crc)
        {
            errors.Add("CRC check failed");
        }

        return new MiamCorePdu(1, MiamPduType.Data, null, errors, length, aircraft, number, ack, compression, encoding, appType, appId, data);
    }

    private static MiamCorePdu DataV2(byte[] h, byte[] body)
    {
        if (h.Length < 7)
        {
            return new MiamCorePdu(2, MiamPduType.Data, "Header truncated", []);
        }

        var (number, ack, compression, encoding, appType) = DataFields(h, 1);
        if (AppIdLength(appType, 2) is not { } idLength)
        {
            return new MiamCorePdu(2, MiamPduType.Data, $"Unknown application type {appType}", [], null, null, number, ack, compression, encoding, appType);
        }

        if (h.Length < 4 + idLength + 2)
        {
            return new MiamCorePdu(2, MiamPduType.Data, "Header truncated", [], null, null, number, ack, compression, encoding, appType);
        }

        var appId = Ascii(h, 4, idLength);
        var crc = (h[4 + idLength] << 8) | h[5 + idLength];
        var errors = new List<string>();
        var data = Body(body, compression, errors);
        if (data is not null && Arinc622.Crc16Arinc(data) != crc)
        {
            errors.Add("CRC check failed");
        }

        return new MiamCorePdu(2, MiamPduType.Data, null, errors, null, null, number, ack, compression, encoding, appType, appId, data);
    }

    private static MiamCorePdu AckV1(byte[] h)
    {
        if (h.Length < 20)
        {
            return new MiamCorePdu(1, MiamPduType.Ack, "Header truncated", []);
        }

        return new MiamCorePdu(1, MiamPduType.Ack, null, [],
            PduLength: (h[1] << 16) | (h[2] << 8) | h[3],
            AircraftId: Ascii(h, 4, 7),
            AckMessageNumber: (h[11] >> 1) & 0x7F,
            TransferResult: (h[12] >> 4) & 0xF);
    }

    private static MiamCorePdu AckV2(byte[] h)
    {
        if (h.Length < 8)
        {
            return new MiamCorePdu(2, MiamPduType.Ack, "Header truncated", []);
        }

        return new MiamCorePdu(2, MiamPduType.Ack, null, [],
            AckMessageNumber: (h[1] >> 1) & 0x7F,
            TransferResult: ((h[1] << 3) | (h[2] >> 5)) & 0xF);
    }

    private static MiamCorePdu Aloha(int version, MiamPduType type, byte[] h)
    {
        if (h.Length < 13)
        {
            return new MiamCorePdu(version, type, "Header truncated", []);
        }

        return new MiamCorePdu(version, type, null, [],
            PduLength: (h[1] << 16) | (h[2] << 8) | h[3],
            AircraftId: Ascii(h, 4, 7),
            Compression: h[11],
            Networks: h[12]);
    }

    private static (int Number, bool Ack, int Compression, int Encoding, int AppType) DataFields(byte[] h, int at) =>
        ((h[at] >> 1) & 0x7F, (h[at] & 1) != 0,
         ((h[at + 1] << 2) | ((h[at + 2] >> 6) & 3)) & 7,
         (h[at + 2] >> 4) & 3,
         h[at + 2] & 0xF);

    /// <summary>Application ID length for the application type; version 2 adds types 8–15 (but 13) of 1–8 characters.</summary>
    private static int? AppIdLength(int appType, int version) => appType switch
    {
        0 => 2,
        1 => 4,
        2 or 3 => 6,
        _ when version == 2 && (appType & 8) != 0 && appType != 0xD => (appType & 7) + 1,
        _ => null,
    };

    private static byte[]? Body(byte[] body, int compression, List<string> errors)
    {
        if (body.Length == 0)
        {
            return null;
        }

        switch (compression)
        {
            case 0:
                return body;
            case 1:
                // Byte by byte, so what was inflated before a damaged or missing part is kept
                // (as libacars does); bodies are a few kilobytes at most.
                var output = new MemoryStream();
                try
                {
                    using var inflate = new DeflateStream(new MemoryStream(body), CompressionMode.Decompress);
                    int c;
                    while ((c = inflate.ReadByte()) >= 0)
                    {
                        output.WriteByte((byte)c);
                    }
                }
                catch (InvalidDataException)
                {
                    errors.Add("Decompression failed");
                }

                return output.ToArray();
            default:
                errors.Add("Unsupported compression algorithm");
                return null;
        }
    }

    /// <summary>CRC-32 as ARINC 665 defines it: polynomial 0x04C11DB7, most significant bit first, initial value all ones.</summary>
    internal static uint Crc32Arinc665(ReadOnlySpan<byte> data, uint crc = 0xFFFFFFFF)
    {
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }

        return crc;
    }

    private static string Ascii(byte[] b, int at, int length) =>
        new([.. b.AsSpan(at, length).ToArray().Select(c => c is >= 0x20 and < 0x7F ? (char)c : '.')]);

    private static int? Number(string s, int at, int length) =>
        s.Length >= at + length && int.TryParse(s.AsSpan(at, length), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static int? FileIdOrAll(string s) => Number(s, 0, 3) ?? (s.StartsWith("FFF", StringComparison.Ordinal) ? 0xFFF : null);

    /// <summary>YYMMDDHHMMSS, 20YY.</summary>
    private static DateTime? Timestamp(string s) =>
        s.Length >= 12 && DateTime.TryParseExact(s[..12], "yyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}

/// <summary>
/// Joins MIAM file segments (frame S) into the file announced by a file transfer request (frame F),
/// per aircraft and file ID, as libacars does: the request gives the size; segments, numbered from 1,
/// are added until that many characters are in. Thread-safe.
/// </summary>
public sealed class MiamFileReassembler(TimeSpan? timeout = null)
{
    /// <summary>How long an unfinished transfer is kept (libacars: 15 minutes).</summary>
    public TimeSpan Timeout { get; } = timeout ?? TimeSpan.FromMinutes(15);

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Aircraft, int FileId), Transfer> _transfers = [];

    /// <summary>
    /// Adds a request or segment (other frames are ignored). Returns the whole file when this
    /// segment completes it, else null.
    /// </summary>
    public string? Add(string aircraft, MiamMessage frame, string frameText, DateTimeOffset at)
    {
        if (frame.FileId is not { } fileId)
        {
            return null;
        }

        lock (_lock)
        {
            foreach (var stale in _transfers.Where(t => at - t.Value.Seen > Timeout).Select(t => t.Key).ToList())
            {
                _transfers.Remove(stale);
            }

            var key = (aircraft, fileId);
            switch (frame.Frame)
            {
                case MiamFrameType.FileTransferRequest:
                    _transfers[key] = new Transfer(frame.FileSize ?? 0) { Seen = at };
                    return null;

                case MiamFrameType.FileSegment when frame.SegmentId is { } segment && _transfers.TryGetValue(key, out var t):
                    t.Seen = at;
                    t.Segments[segment] = Miam.SegmentData(frameText);

                    // Complete once segments 1..n are all in and hold the announced number of characters.
                    var text = new StringBuilder();
                    for (var i = 1; t.Segments.TryGetValue(i, out var part); i++)
                    {
                        text.Append(part);
                    }

                    if (t.Size > 0 && text.Length >= t.Size)
                    {
                        _transfers.Remove(key);
                        return text.ToString();
                    }

                    return null;

                default:
                    return null;
            }
        }
    }

    private sealed class Transfer(int size)
    {
        public int Size { get; } = size;

        public SortedDictionary<int, string> Segments { get; } = [];

        public DateTimeOffset Seen { get; set; }
    }
}
