using System.Text;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// HFDL protocol data units, as carried in one burst (ARINC 635 / ICAO Annex 10 Vol III §11).
/// Field layouts follow the ICAO HFDL technical manual and were cross-checked against
/// dumphfdl and real FLEX-8400 recordings. Ground stations and aircraft are given by ID:
/// ground-station IDs index the system table, aircraft IDs are assigned per frequency at logon.
/// </summary>
public abstract record HfdlPdu;

/// <summary>A ground station's reason for an upcoming change, carried in its squitter.</summary>
public enum HfdlChangeNote
{
    None = 0,
    ChannelDown = 1,
    UpcomingFrequencyChange = 2,
    GroundStationDown = 3,
}

/// <summary>One ground station's status in a squitter: whether it is synchronised to UTC and which of its frequencies are in use.</summary>
/// <param name="FrequencyMask">Bit <c>i</c> set: the station's <c>i</c>-th system-table frequency is in use.</param>
public sealed record HfdlGroundStationStatus(int Id, bool UtcSync, uint FrequencyMask)
{
    /// <summary>Indexes into the station's system-table frequency list.</summary>
    public IEnumerable<int> FrequencyIndexes => HfdlPduParser.Bits(FrequencyMask);
}

/// <summary>Squitter (SPDU): sent by every ground station in slot 0 of each 32 s frame on each of its frequencies.</summary>
/// <param name="FrameIndex">Index of this 32 s frame, 0–4095.</param>
/// <param name="Stations">The sender first, then two other stations.</param>
public sealed record HfdlSquitter(
    int GroundStationId,
    int Version,
    bool RlsInUse,
    bool Iso8208Supported,
    HfdlChangeNote ChangeNote,
    int FrameIndex,
    int FrameOffset,
    int MinPriority,
    int SystemTableVersion,
    IReadOnlyList<HfdlGroundStationStatus> Stations) : HfdlPdu;

/// <summary>Media access PDU: link-layer PDUs between one ground station and one or more aircraft.</summary>
/// <param name="AircraftIds">Uplink: every addressed aircraft. Downlink: the sender.</param>
public sealed record HfdlMpdu(
    bool Downlink,
    int GroundStationId,
    bool UtcSync,
    IReadOnlyList<int> AircraftIds,
    IReadOnlyList<HfdlLpdu> Lpdus,
    bool Truncated) : HfdlPdu;

/// <summary>Known LPDU types (first octet).</summary>
public static class HfdlLpduType
{
    public const int UnnumberedData = 0x0D;
    public const int UnnumberedAckedData = 0x1D;
    public const int LogonDenied = 0x2F;
    public const int LogoffRequest = 0x3F;
    public const int LogonResume = 0x4F;
    public const int LogonResumeConfirm = 0x5F;
    public const int LogonRequestNormal = 0x8F;
    public const int LogonConfirm = 0x9F;
    public const int LogonRequestDls = 0xBF;

    public static string Name(int type) => type switch
    {
        UnnumberedData => "Unnumbered data",
        UnnumberedAckedData => "Unnumbered acked data",
        LogonDenied => "Logon denied",
        LogoffRequest => "Logoff request",
        LogonResume => "Logon resume",
        LogonResumeConfirm => "Logon resume confirm",
        LogonRequestNormal => "Logon request",
        LogonConfirm => "Logon confirm",
        LogonRequestDls => "Logon request (DLS)",
        _ => $"LPDU 0x{type:X2}",
    };
}

/// <summary>Link PDU for one aircraft.</summary>
/// <param name="AircraftId">Aircraft ID on this frequency: the destination of an uplink, the source of a downlink.</param>
/// <param name="IcaoAddress">24-bit ICAO address, carried by logon, logoff and logon-confirm LPDUs.</param>
/// <param name="AssignedAircraftId">Aircraft ID assigned by a logon confirm.</param>
/// <param name="ReasonCode">Logoff or logon-denied reason.</param>
public sealed record HfdlLpdu(
    int AircraftId,
    bool CrcOk,
    int Type,
    uint? IcaoAddress,
    int? AssignedAircraftId,
    int? ReasonCode,
    HfnPdu? Network,
    byte[] Octets)
{
    public string TypeName => HfdlLpduType.Name(Type);

    public string? ReasonText => ReasonCode is not { } code ? null
        : Type == HfdlLpduType.LogonDenied
            ? code switch { 1 => "Aircraft ID not available", 2 => "RLS not supported", _ => $"reason {code}" }
            : code switch
            {
                1 => "Not within slot boundaries",
                2 => "Downlink in uplink slot",
                3 => "RLS protocol error",
                4 => "Invalid aircraft ID",
                5 => "RLS not supported",
                6 => "Other",
                _ => $"reason {code}",
            };
}

/// <summary>HFDL network-layer PDU (after an unnumbered-data LPDU type octet).</summary>
public abstract record HfnPdu(int Type)
{
    public const int SystemTable = 0xD0;
    public const int PerformanceData = 0xD1;
    public const int SystemTableRequest = 0xD2;
    public const int FrequencyData = 0xD5;
    public const int DelayedEcho = 0xDE;
    public const int EnvelopedData = 0xFF;
}

/// <summary>An aircraft's position report shared by performance and frequency data.</summary>
public sealed record HfdlAircraftPosition(double Latitude, double Longitude, TimeSpan UtcTime);

/// <summary>Per-rate MPDU counts in performance data.</summary>
public sealed record HfdlRateCounts(int Bps300, int Bps600, int Bps1200, int Bps1800)
{
    public int Total => Bps300 + Bps600 + Bps1200 + Bps1800;
}

/// <summary>Performance data: an aircraft's position and link statistics, sent periodically.</summary>
/// <param name="FrequencyIndex">Index into <paramref name="GroundStationId"/>'s system-table frequency list.</param>
public sealed record HfnPerformanceData(
    string FlightId,
    HfdlAircraftPosition Position,
    int Version,
    int FlightLeg,
    int GroundStationId,
    int FrequencyIndex,
    int FrequencySearchesPreviousLeg,
    int FrequencySearchesCurrentLeg,
    int HfDataDisabledPreviousLeg,
    int HfDataDisabledCurrentLeg,
    HfdlRateCounts MpdusReceived,
    HfdlRateCounts MpdusReceivedWithErrors,
    HfdlRateCounts MpdusSent,
    HfdlRateCounts MpdusDelivered,
    int SpdusReceived,
    int SpdusReceivedWithErrors,
    int FrequencyChangeCode) : HfnPdu(PerformanceData)
{
    public string FrequencyChangeText => FrequencyChangeCode switch
    {
        0 => "First search this flight leg",
        1 => "Too many NACKs",
        2 => "Squitters no longer received",
        3 => "HFDL disabled",
        4 => "Ground station frequency change",
        5 => "Ground station or channel down",
        6 => "Poor uplink quality",
        7 => "No change",
        _ => $"code {FrequencyChangeCode}",
    };
}

/// <summary>Which of a ground station's frequencies an aircraft hears and listens on.</summary>
public sealed record HfdlPropagatingFrequencies(int GroundStationId, uint HeardMask, uint ListeningMask);

/// <summary>Frequency data: the ground-station frequencies an aircraft can hear.</summary>
public sealed record HfnFrequencyData(
    string FlightId,
    HfdlAircraftPosition Position,
    IReadOnlyList<HfdlPropagatingFrequencies> Stations) : HfnPdu(FrequencyData);

/// <summary>
/// One part of a system table broadcast. The parts' payloads, joined in part order, make the
/// table (see <see cref="HfdlSystemTableAssembler"/>).
/// </summary>
/// <param name="PartNumber">0-based.</param>
/// <param name="Payload">This part's share of the table (what follows the 5-octet header).</param>
public sealed record HfnSystemTable(int Version, int PartNumber, int PartCount, byte[] Payload) : HfnPdu(SystemTable);

public sealed record HfnSystemTableRequest(int RequestData) : HfnPdu(SystemTableRequest);

public sealed record HfnDelayedEcho() : HfnPdu(DelayedEcho);

/// <summary>Enveloped data: carries an ACARS message (or something unrecognised).</summary>
public sealed record HfnEnvelopedData(AcarsMessage? Acars, byte[] Payload) : HfnPdu(EnvelopedData);

/// <summary>Any other HFNPDU, kept as octets.</summary>
public sealed record HfnUnknown(int RawType, byte[] Payload) : HfnPdu(RawType);

/// <summary>An ACARS block (ARINC 618), with parity bits removed.</summary>
/// <param name="Ack">Technical acknowledgement: a block ID, or <c>!</c> for NAK.</param>
/// <param name="MessageNumber">Downlink only: message sequence number (4 characters).</param>
/// <param name="FlightId">Downlink only.</param>
/// <param name="FinalBlock">ETX (last block) rather than ETB (more blocks follow).</param>
public sealed record AcarsMessage(
    char Mode,
    string Registration,
    char Ack,
    string Label,
    char BlockId,
    string? MessageNumber,
    string? FlightId,
    string Text,
    bool CrcOk,
    bool FinalBlock)
{
    /// <summary>Downlink blocks have numeric block IDs.</summary>
    public bool IsDownlink => BlockId is >= '0' and <= '9';

    /// <summary>Registration without the leading dots.</summary>
    public string Tail => Registration.TrimStart('.');

    /// <summary>Blocks joined into this message by <see cref="AcarsReassembler"/>; 1 for a single block.</summary>
    public int Blocks { get; init; } = 1;

    /// <summary>A final block whose earlier blocks were not received: <see cref="Text"/> is only its own part.</summary>
    public bool EarlierBlocksMissing { get; init; }

    /// <summary>Text is the whole message: a final block, with no earlier blocks missing.</summary>
    public bool IsComplete => FinalBlock && !EarlierBlocksMissing;

    /// <summary>
    /// The ADS-C or CPDLC message (ARINC 622) in the text, or null; only for a complete message,
    /// since a part of one cannot be decoded. Decodes on each call.
    /// </summary>
    public FlexDecoder.Modes.Acars.Arinc622Message? DecodeApplication() =>
        IsComplete ? FlexDecoder.Modes.Acars.AcarsApplications.Decode(Label, Text, IsDownlink) : null;

    /// <summary>
    /// For the MIAM file segment that completed a file: the whole file, as
    /// <see cref="AcarsReassembler"/> joined it.
    /// </summary>
    public string? MiamFile { get; init; }

    /// <summary>The MIAM frame (labels MA, H1) in the text, or null; only for a complete message. Decodes on each call.</summary>
    public FlexDecoder.Modes.Acars.MiamMessage? DecodeMiam() =>
        IsComplete && FlexDecoder.Modes.Acars.Miam.IsMiamLabel(Label)
            ? FlexDecoder.Modes.Acars.Miam.Parse(MiamText, MiamFile)
            : null;

    /// <summary>The text MIAM sees: after the H1 sublabel and MFI.</summary>
    internal string MiamText => FlexDecoder.Modes.Acars.Arinc622.StripSublabelAndMfi(Label, Text, IsDownlink);
}

/// <summary>Turns the octets of a decoded burst into PDUs.</summary>
public static class HfdlPduParser
{
    private const byte Soh = 0x01;
    private const byte Stx = 0x02;
    private const byte Etx = 0x03;
    private const byte Etb = 0x17;
    private const byte Del = 0x7F;
    private const byte Nak = 0x15;

    /// <summary>Parses a frame whose header CRC checked; null if it did not.</summary>
    public static HfdlPdu? Parse(HfdlFrame frame) =>
        !frame.CrcOk ? null
        : frame.Kind == HfdlFrameKind.Spdu ? ParseSquitter(frame.Octets)
        : ParseMpdu(frame.Octets, frame.CheckedLength);

    public static HfdlSquitter ParseSquitter(ReadOnlySpan<byte> b)
    {
        if (b.Length < HfdlFrame.SpduLength)
        {
            throw new ArgumentException("A squitter is 64 octets.", nameof(b));
        }

        var stations = new[]
        {
            new HfdlGroundStationStatus(b[1] & 0x7F, (b[1] & 0x80) != 0, (uint)((b[54] >> 4) | (b[55] << 4) | (b[56] << 12))),
            new HfdlGroundStationStatus(b[57] & 0x7F, (b[57] & 0x80) != 0, (uint)(b[58] | (b[59] << 8) | ((b[60] & 0xF) << 16))),
            new HfdlGroundStationStatus((b[60] >> 4) | ((b[61] & 7) << 4), (b[61] & 8) != 0, (uint)((b[61] >> 4) | (b[62] << 4) | (b[63] << 12))),
        };
        return new HfdlSquitter(
            b[1] & 0x7F,
            (b[0] >> 2) & 3,
            (b[0] & 2) != 0,
            (b[0] & 0x20) != 0,
            (HfdlChangeNote)(b[0] >> 6),
            b[2] | ((b[3] & 0xF) << 8),
            b[3] >> 4,
            b[52] & 0xF,
            b[53] | ((b[54] & 0xF) << 8),
            stations);
    }

    /// <param name="headerLength">Header length before its CRC, as <see cref="HfdlFrame.From"/> found it.</param>
    public static HfdlMpdu ParseMpdu(byte[] b, int headerLength)
    {
        var downlink = (b[0] & 2) != 0;
        var data = headerLength + 2; // first LPDU, after the header CRC
        var lpdus = new List<HfdlLpdu>();
        var truncated = false;

        if (downlink)
        {
            // Octet 1: destination ground station; octet 2: source aircraft; octets 6…: LPDU sizes − 1.
            var count = (b[0] >> 2) & 0xF;
            var aircraft = b[2];
            for (var i = 0; i < count && !truncated; i++)
            {
                truncated = !TakeLpdu(b, ref data, b[6 + i] + 1, aircraft, downlink, lpdus);
            }

            return new HfdlMpdu(true, b[1] & 0x7F, (b[1] & 0x80) != 0, [aircraft], lpdus, truncated);
        }

        // Uplink: octet 1 is the source station; then per aircraft its ID, LPDU count (high nibble) and sizes.
        var aircraftCount = ((b[0] >> 4) & 7) + 1;
        var ids = new List<int>();
        var at = 2;
        for (var a = 0; a < aircraftCount && !truncated; a++)
        {
            var id = b[at];
            var count = b[at + 1] >> 4;
            ids.Add(id);
            for (var i = 0; i < count && !truncated; i++)
            {
                truncated = !TakeLpdu(b, ref data, b[at + 2 + i] + 1, id, downlink, lpdus);
            }

            at += 2 + count;
        }

        return new HfdlMpdu(false, b[1] & 0x7F, (b[1] & 0x80) != 0, ids, lpdus, truncated);
    }

    private static bool TakeLpdu(byte[] b, ref int at, int length, int aircraft, bool downlink, List<HfdlLpdu> into)
    {
        if (at + length > b.Length)
        {
            return false;
        }

        into.Add(ParseLpdu(b.AsSpan(at, length), aircraft, downlink));
        at += length;
        return true;
    }

    /// <summary>Parses one LPDU including its 2-octet CRC.</summary>
    public static HfdlLpdu ParseLpdu(ReadOnlySpan<byte> b, int aircraftId, bool downlink)
    {
        var octets = b.ToArray();
        if (b.Length < 3 || !HfdlCoding.CrcMatches(octets, b.Length - 2))
        {
            return new HfdlLpdu(aircraftId, false, b.Length > 0 ? b[0] : -1, null, null, null, null, octets);
        }

        var body = b[..^2];
        var type = body[0];
        uint? icao = null;
        int? assigned = null;
        int? reason = null;
        var used = body.Length;
        switch (type)
        {
            case HfdlLpduType.UnnumberedData or HfdlLpduType.UnnumberedAckedData:
                used = 1;
                break;
            case HfdlLpduType.LogonDenied or HfdlLpduType.LogoffRequest when body.Length >= 5:
                icao = IcaoAddress(body[1..]);
                reason = body[4];
                used = 5;
                break;
            case HfdlLpduType.LogonConfirm or HfdlLpduType.LogonResumeConfirm when body.Length >= 8:
                icao = IcaoAddress(body[1..]);
                assigned = body[4];
                used = 8;
                break;
            case HfdlLpduType.LogonResume or HfdlLpduType.LogonRequestNormal or HfdlLpduType.LogonRequestDls when body.Length >= 4:
                icao = IcaoAddress(body[1..]);
                used = 4;
                break;
        }

        var network = used < body.Length ? ParseHfnpdu(body[used..], downlink) : null;
        return new HfdlLpdu(aircraftId, true, type, icao, assigned, reason, network, octets);
    }

    /// <summary>Parses an HFNPDU (starting with its 0xFF marker).</summary>
    public static HfnPdu? ParseHfnpdu(ReadOnlySpan<byte> b, bool downlink)
    {
        if (b.Length < 2 || b[0] != 0xFF)
        {
            return b.Length > 0 ? new HfnUnknown(b[0], b.ToArray()) : null;
        }

        var type = b[1];
        switch (type)
        {
            case HfnPdu.SystemTable when b.Length >= 5:
                return new HfnSystemTable((b[3] >> 4) | (b[4] << 4), b[2] & 0xF, (b[2] >> 4) + 1, b[5..].ToArray());
            case HfnPdu.SystemTableRequest when b.Length >= 4:
                return new HfnSystemTableRequest(b[2] | (b[3] << 8));
            case HfnPdu.PerformanceData when b.Length >= 47:
                return new HfnPerformanceData(
                    FlightId(b.Slice(2, 6)),
                    AircraftPosition(b),
                    b[15],
                    b[16],
                    b[17] & 0x7F,
                    b[18],
                    U16(b, 19),
                    U16(b, 21),
                    U16(b, 23),
                    U16(b, 25),
                    Counts(b, 27),
                    Counts(b, 31),
                    Counts(b, 38),
                    Counts(b, 42),
                    U16(b, 35),
                    b[37],
                    b[46] & 0xF);
            case HfnPdu.FrequencyData when b.Length >= 15:
                var stations = new List<HfdlPropagatingFrequencies>();
                for (var at = 15; at + 6 <= b.Length && stations.Count < 6; at += 6)
                {
                    stations.Add(new HfdlPropagatingFrequencies(
                        b[at] & 0x7F,
                        (uint)(b[at + 1] | (b[at + 2] << 8) | ((b[at + 3] & 0xF) << 16)),
                        (uint)((b[at + 3] >> 4) | (b[at + 4] << 4) | (b[at + 5] << 12))));
                }

                return new HfnFrequencyData(FlightId(b.Slice(2, 6)), AircraftPosition(b), stations);
            case HfnPdu.DelayedEcho:
                return new HfnDelayedEcho();
            case HfnPdu.EnvelopedData:
                var payload = b[2..].ToArray();
                return new HfnEnvelopedData(payload.Length > 0 && payload[0] == Soh ? ParseAcars(payload.AsSpan(1), downlink) : null, payload);
            default:
                return new HfnUnknown(type, b[2..].ToArray());
        }
    }

    /// <summary>
    /// Parses an ACARS block after its SOH: mode, registration (7), ack, label (2), block ID,
    /// then STX and text (downlinks begin with message number and flight ID), ETX or ETB,
    /// 2-octet BCS (CRC-16/KERMIT over everything after SOH) and DEL. Null if not a block.
    /// </summary>
    public static AcarsMessage? ParseAcars(ReadOnlySpan<byte> b, bool downlink)
    {
        // Shortest: 12 header characters + ETX + BCS (2) + DEL.
        if (b.Length < 16 || b[^1] != Del)
        {
            return null;
        }

        var crcOk = Kermit(b[..^1]) == 0;
        var n = b.Length - 3; // drop BCS and DEL
        var c = new char[n];
        for (var i = 0; i < n; i++)
        {
            c[i] = (char)(b[i] & 0x7F);
        }

        bool final;
        if (c[n - 1] == Etx)
        {
            final = true;
        }
        else if (c[n - 1] == Etb)
        {
            final = false;
        }
        else
        {
            return null;
        }

        n--;
        var mode = c[0];
        var registration = new string(c, 1, 7);
        var ack = c[8] == Nak ? '!' : c[8];
        var label = new string(c, 9, 2).Replace((char)Del, 'd');
        var block = c[11];
        var at = 12;
        string? number = null;
        string? flight = null;
        var text = "";
        if (at < n)
        {
            if (c[at] != Stx)
            {
                return null;
            }

            at++;
            var isDownlink = block is >= '0' and <= '9';
            if (isDownlink && n - at >= 10)
            {
                number = new string(c, at, 4);
                flight = new string(c, at + 4, 6);
                at += 10;
            }

            var sb = new StringBuilder(n - at);
            for (var i = at; i < n; i++)
            {
                sb.Append(c[i] == '\0' ? '.' : c[i]);
            }

            text = sb.ToString();
        }

        _ = downlink;
        return new AcarsMessage(mode, registration, ack, label, block, number, flight, text, crcOk, final);
    }

    internal static IEnumerable<int> Bits(uint mask)
    {
        for (var i = 0; i < 20; i++)
        {
            if (((mask >> i) & 1) != 0)
            {
                yield return i;
            }
        }
    }

    /// <summary>ICAO address: three octets, each sent bit-reversed.</summary>
    private static uint IcaoAddress(ReadOnlySpan<byte> b) =>
        ((uint)Reverse(b[0]) << 16) | ((uint)Reverse(b[1]) << 8) | Reverse(b[2]);

    private static byte Reverse(byte v)
    {
        var r = 0;
        for (var i = 0; i < 8; i++)
        {
            r = (r << 1) | ((v >> i) & 1);
        }

        return (byte)r;
    }

    private static string FlightId(ReadOnlySpan<byte> b)
    {
        var sb = new StringBuilder(b.Length);
        foreach (var x in b)
        {
            var ch = (char)(x & 0x7F);
            sb.Append(ch is >= ' ' and < (char)Del ? ch : ' ');
        }

        return sb.ToString().Trim();
    }

    /// <summary>Latitude and longitude as 20-bit two's complement, 180° / 0x7FFFF per unit; time in units of 2 s.</summary>
    private static HfdlAircraftPosition AircraftPosition(ReadOnlySpan<byte> b)
    {
        var lat = b[8] | (b[9] << 8) | ((b[10] & 0xF) << 16);
        var lon = (b[10] >> 4) | (b[11] << 4) | (b[12] << 12);
        return new HfdlAircraftPosition(Coordinate(lat), Coordinate(lon), TimeSpan.FromSeconds(2 * U16(b, 13)));
    }

    private static double Coordinate(int raw20)
    {
        var signed = (raw20 << 12) >> 12;
        return signed * 180.0 / 0x7FFFF;
    }

    private static int U16(ReadOnlySpan<byte> b, int at) => b[at] | (b[at + 1] << 8);

    private static HfdlRateCounts Counts(ReadOnlySpan<byte> b, int at) => new(b[at + 3], b[at + 2], b[at + 1], b[at]);

    /// <summary>CRC-16/KERMIT (reflected CCITT, initial 0); 0 over data followed by its CRC.</summary>
    private static ushort Kermit(ReadOnlySpan<byte> b)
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
}
