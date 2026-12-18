using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Acars;

/// <summary>An ADS-C message (ARINC 745): a list of tagged groups.</summary>
/// <param name="Error">Set when a tag could not be parsed; the tags before it are kept.</param>
public sealed record AdscMessage(bool Downlink, IReadOnlyList<AdscTag> Tags, string? Error)
{
    /// <summary>The first position-bearing report, if any.</summary>
    public AdscBasicReport? Position => Tags.OfType<AdscBasicReport>().FirstOrDefault();

    public string? FlightId => Tags.OfType<AdscFlightId>().FirstOrDefault()?.Id;

    public uint? IcaoAddress => Tags.OfType<AdscAirframeId>().FirstOrDefault()?.IcaoAddress;
}

/// <summary>One ADS-C tag (group).</summary>
public abstract record AdscTag(int Tag)
{
    public abstract string Name { get; }
}

/// <summary>A tag with no data or only a contract number.</summary>
public sealed record AdscSimpleTag(int Tag, string Label, int? ContractNumber) : AdscTag(Tag)
{
    public override string Name => Label;
}

/// <summary>Basic report and the event reports that share its layout (tags 7, 9, 10, 18, 19, 20).</summary>
/// <param name="SecondsPastHour">Time of the position, seconds past the hour (0.125 s steps).</param>
/// <param name="Accuracy">Figure of merit, 0 (complete loss) to 7 (&lt; 0.05 nm).</param>
public sealed record AdscBasicReport(
    int Tag,
    double Latitude,
    double Longitude,
    int AltitudeFt,
    double SecondsPastHour,
    int Accuracy,
    bool NavRedundancy,
    bool TcasHealthy) : AdscTag(Tag)
{
    public override string Name => Tag switch
    {
        7 => "Basic report",
        9 => "Emergency basic report",
        10 => "Lateral deviation change event",
        18 => "Vertical rate change event",
        19 => "Altitude range event",
        20 => "Waypoint change event",
        _ => $"Report {Tag}",
    };

    public string AccuracyText => Accuracy switch
    {
        0 => "complete loss of navigation",
        1 => "< 30 nm",
        2 => "< 15 nm",
        3 => "< 8 nm",
        4 => "< 4 nm",
        5 => "< 1 nm",
        6 => "< 0.25 nm",
        _ => "< 0.05 nm",
    };
}

public sealed record AdscFlightId(string Id) : AdscTag(12)
{
    public override string Name => "Flight ID";
}

/// <summary>Next and next+1 waypoints. ETA is seconds after the report.</summary>
public sealed record AdscPredictedRoute(
    double NextLatitude, double NextLongitude, int NextAltitudeFt, int NextEtaSeconds,
    double NextNextLatitude, double NextNextLongitude, int NextNextAltitudeFt) : AdscTag(13)
{
    public override string Name => "Predicted route";
}

/// <summary>Earth (tag 14: true track, ground speed) or air (tag 15: true heading, Mach) reference data.</summary>
/// <param name="Speed">Ground speed in knots (earth), or Mach (air).</param>
public sealed record AdscReferenceData(int Tag, bool DirectionValid, double Direction, double Speed, int VerticalRateFtMin) : AdscTag(Tag)
{
    public bool Earth => Tag == 14;

    public override string Name => Earth ? "Earth reference data" : "Air reference data";
}

public sealed record AdscMeteo(double WindSpeedKt, bool WindDirectionValid, double WindDirection, double TemperatureC) : AdscTag(16)
{
    public override string Name => "Meteo data";
}

public sealed record AdscAirframeId(uint IcaoAddress) : AdscTag(17)
{
    public override string Name => "Airframe ID";
}

/// <summary>Intermediate projection (tag 22): distance and track from the present position.</summary>
public sealed record AdscIntermediateProjection(double DistanceNm, bool TrackValid, double Track, int AltitudeFt, int EtaSeconds) : AdscTag(22)
{
    public override string Name => "Intermediate projection";
}

/// <summary>Fixed projection (tag 23).</summary>
public sealed record AdscFixedProjection(double Latitude, double Longitude, int AltitudeFt, int EtaSeconds) : AdscTag(23)
{
    public override string Name => "Fixed projection";
}

public sealed record AdscNack(int ContractNumber, int Reason, int? ExtendedData) : AdscTag(4)
{
    public override string Name => "Negative acknowledgement";

    public string ReasonText => Reason switch
    {
        1 => "Duplicate group tag",
        2 => "Duplicate reporting interval tag",
        3 => "Event contract request with no data",
        4 => "Improper operational mode tag",
        5 => "Cancel request of a contract which does not exist",
        6 => "Requested contract already exists",
        7 => "Undefined contract request tag",
        8 => "Undefined error",
        9 => "Not enough data in request",
        10 => "Invalid altitude range",
        11 => "Vertical speed threshold is 0",
        12 => "Aircraft intent projection time is 0",
        13 => "Lateral deviation threshold is 0",
        _ => $"reason {Reason}",
    };
}

public sealed record AdscNoncompliance(int ContractNumber, IReadOnlyList<(int Tag, bool Unrecognized, bool WholeGroup, IReadOnlyList<int> Parameters)> Groups) : AdscTag(5)
{
    public override string Name => "Noncompliance notification";
}

/// <summary>Disconnect reason (the payload of a DIS message).</summary>
public sealed record AdscDisconnect(int Reason) : AdscTag(255)
{
    public override string Name => "Disconnect";

    public string ReasonText => Reason switch
    {
        0 => "reason not specified",
        1 => "congestion",
        2 => "application not available",
        8 => "normal disconnect",
        _ => $"reason {Reason}",
    };
}

/// <summary>Uplink: a periodic (7), event (8) or emergency periodic (9) contract request with its requested groups.</summary>
public sealed record AdscContractRequest(int Tag, int ContractNumber, IReadOnlyList<AdscRequestGroup> Groups) : AdscTag(Tag)
{
    public override string Name => Tag switch
    {
        7 => "Periodic contract request",
        8 => "Event contract request",
        _ => "Emergency periodic contract request",
    };
}

/// <summary>One requested group in a contract request.</summary>
/// <param name="Text">What was asked for, e.g. "Reporting interval 64 s" or "Predicted route every 1".</param>
public sealed record AdscRequestGroup(int Tag, string Text);

/// <summary>Parses ADS-C payloads (ARINC 745 tag groups).</summary>
public static class Adsc
{
    public static AdscMessage Parse(ReadOnlySpan<byte> b, bool downlink, bool disconnect = false)
    {
        var tags = new List<AdscTag>();
        if (disconnect)
        {
            return b.Length >= 1
                ? new AdscMessage(downlink, [new AdscDisconnect(b[0])], null)
                : new AdscMessage(downlink, [], "empty disconnect");
        }

        var at = 0;
        while (at < b.Length)
        {
            var tag = b[at];
            var used = downlink ? Downlink(b[(at + 1)..], tag, tags) : Uplink(b[(at + 1)..], tag, tags);
            if (used < 0)
            {
                return new AdscMessage(downlink, tags, $"cannot parse tag {tag} at octet {at}");
            }

            at += 1 + used;
        }

        return new AdscMessage(downlink, tags, null);
    }

    private static int Downlink(ReadOnlySpan<byte> b, int tag, List<AdscTag> into)
    {
        switch (tag)
        {
            case 3 when b.Length >= 1:
                into.Add(new AdscSimpleTag(3, "Acknowledgement", b[0]));
                return 1;
            case 4 when b.Length >= 2:
                var extended = b[1] is 1 or 2 or 7;
                if (extended && b.Length < 3)
                {
                    return -1;
                }

                into.Add(new AdscNack(b[0], b[1], extended ? b[2] : null));
                return extended ? 3 : 2;
            case 5 when b.Length >= 2:
                return Noncompliance(b, into);
            case 6:
                into.Add(new AdscSimpleTag(6, "Cancel emergency mode", null));
                return 0;
            case 7 or 9 or 10 or 18 or 19 or 20 when b.Length >= 10:
                var r = new Bits(b[..10]);
                var lat = Coordinate(r.Read(21));
                var lon = Coordinate(r.Read(21));
                var alt = Signed(r.Read(16), 16) * 4;
                var time = r.Read(15) * 0.125;
                var flags = r.Read(7);
                into.Add(new AdscBasicReport(tag, lat, lon, alt, time, (int)((flags >> 1) & 7), (flags & 1) != 0, ((flags >> 4) & 1) != 0));
                return 10;
            case 12 when b.Length >= 6:
                var f = new Bits(b[..6]);
                var id = new StringBuilder(8);
                for (var i = 0; i < 8; i++)
                {
                    var c = f.Read(6);
                    id.Append((char)((c & 0x20) == 0 ? c + 0x40 : c));
                }

                into.Add(new AdscFlightId(id.ToString().Trim()));
                return 6;
            case 13 when b.Length >= 17:
                var p = new Bits(b[..17]);
                into.Add(new AdscPredictedRoute(
                    Coordinate(p.Read(21)), Coordinate(p.Read(21)), Signed(p.Read(16), 16) * 4, (int)p.Read(14),
                    Coordinate(p.Read(21)), Coordinate(p.Read(21)), Signed(p.Read(16), 16) * 4));
                return 17;
            case 14 or 15 when b.Length >= 5:
                var e = new Bits(b[..5]);
                var invalid = e.Read(1) != 0;
                var direction = Heading(e.Read(12));
                var speed = e.Read(13) / 2.0;
                var vs = Signed(e.Read(12), 12) * 16;
                // Earth: ground speed in knots (0.5 kt units). Air: Mach in 0.0005 units.
                into.Add(new AdscReferenceData(tag, !invalid, direction, tag == 14 ? speed : speed / 1000.0, vs));
                return 5;
            case 16 when b.Length >= 4:
                var m = new Bits(b[..4]);
                var windSpeed = m.Read(9) / 2.0;
                var windInvalid = m.Read(1) != 0;
                var windDir = Angle(m.Read(9), 9, 7);
                var temp = Signed(m.Read(12), 12) * (512.0 - (256.0 / 1024)) / 0x7FF;
                into.Add(new AdscMeteo(windSpeed, !windInvalid, windDir, temp));
                return 4;
            case 17 when b.Length >= 3:
                into.Add(new AdscAirframeId((uint)((b[0] << 16) | (b[1] << 8) | b[2])));
                return 3;
            case 22 when b.Length >= 8:
                var ip = new Bits(b[..8]);
                var distance = ip.Read(16) / 8.0;
                var trackInvalid = ip.Read(1) != 0;
                into.Add(new AdscIntermediateProjection(distance, !trackInvalid, Heading(ip.Read(12)), Signed(ip.Read(16), 16) * 4, (int)ip.Read(14)));
                return 8;
            case 23 when b.Length >= 9:
                var fp = new Bits(b[..9]);
                into.Add(new AdscFixedProjection(Coordinate(fp.Read(21)), Coordinate(fp.Read(21)), Signed(fp.Read(16), 16) * 4, (int)fp.Read(14)));
                return 9;
            default:
                return -1;
        }
    }

    private static int Noncompliance(ReadOnlySpan<byte> b, List<AdscTag> into)
    {
        var contract = b[0];
        var count = b[1];
        var at = 2;
        var groups = new List<(int, bool, bool, IReadOnlyList<int>)>();
        for (var g = 0; g < count; g++)
        {
            if (at + 2 > b.Length)
            {
                return -1;
            }

            var tag = b[at];
            var unrecognized = (b[at + 1] & 0x80) != 0;
            var whole = (b[at + 1] & 0x40) != 0;
            var n = (unrecognized || whole) ? 0 : b[at + 1] & 0xF;
            at += 2;
            var parameters = new List<int>();
            var octets = (n / 2) + (n % 2);
            if (at + octets > b.Length)
            {
                return -1;
            }

            for (var i = 0; i < n; i++)
            {
                var octet = b[at + (i / 2)];
                parameters.Add(i % 2 == 0 ? octet >> 4 : octet & 0xF);
            }

            at += octets;
            groups.Add((tag, unrecognized, whole, parameters));
        }

        into.Add(new AdscNoncompliance(contract, groups));
        return at;
    }

    private static int Uplink(ReadOnlySpan<byte> b, int tag, List<AdscTag> into)
    {
        switch (tag)
        {
            case 1:
                into.Add(new AdscSimpleTag(1, "Cancel all contracts and terminate connection", null));
                return 0;
            case 2 when b.Length >= 1:
                into.Add(new AdscSimpleTag(2, "Cancel contract", b[0]));
                return 1;
            case 6 when b.Length >= 1:
                into.Add(new AdscSimpleTag(6, "Cancel emergency mode", b[0]));
                return 1;
            case 7 or 8 or 9 when b.Length >= 1:
                var groups = new List<AdscRequestGroup>();
                var at = 1;
                while (at < b.Length && b[at] is >= 10 and <= 21)
                {
                    var used = RequestGroup(b[(at + 1)..], b[at], groups);
                    if (used < 0)
                    {
                        return -1;
                    }

                    at += 1 + used;
                }

                into.Add(new AdscContractRequest(tag, b[0], groups));
                return at;
            default:
                return -1;
        }
    }

    private static int RequestGroup(ReadOnlySpan<byte> b, int tag, List<AdscRequestGroup> into)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (tag)
        {
            case 10 when b.Length >= 1:
                into.Add(new(tag, string.Create(inv, $"Report when lateral deviation exceeds {b[0] / 8.0:0.###} nm")));
                return 1;
            case 11 when b.Length >= 1:
                // ARINC 745: a scaling factor of 1, 8, 64 or 512 s, times the rate plus one (as libacars).
                var scale = 1 << (3 * (b[0] >> 6));
                into.Add(new(tag, $"Reporting interval {scale * ((b[0] & 0x3F) + 1)} s"));
                return 1;
            case >= 12 and <= 17 when b.Length >= 1:
                var what = tag switch
                {
                    12 => "Flight ID",
                    13 => "Predicted route",
                    14 => "Earth reference data",
                    15 => "Air reference data",
                    16 => "Meteo data",
                    _ => "Airframe ID",
                };
                into.Add(new(tag, $"{what} every {b[0]} report(s)"));
                return 1;
            case 18 when b.Length >= 1:
                into.Add(new(tag, $"Report when vertical speed is {(sbyte)b[0] * 64} ft/min"));
                return 1;
            case 19 when b.Length >= 4:
                into.Add(new(tag, $"Report when altitude out of range {Signed((uint)((b[2] << 8) | b[3]), 16) * 4}–{Signed((uint)((b[0] << 8) | b[1]), 16) * 4} ft"));
                return 4;
            case 20:
                into.Add(new(tag, "Report waypoint changes"));
                return 0;
            case 21 when b.Length >= 2:
                into.Add(new(tag, $"Aircraft intent every {b[0]} report(s), projection {b[1]} min"));
                return 2;
            default:
                return -1;
        }
    }

    /// <summary>21-bit two's complement, MSB weight 90°: ±180°.</summary>
    internal static double Coordinate(uint raw) => Signed(raw, 21) * (180.0 - (90.0 / (1 << 19))) / 0xFFFFF;

    /// <summary>12-bit two's complement, MSB weight 90°; returned as 0–360°.</summary>
    private static double Heading(uint raw) => Angle(raw, 12, 10);

    private static double Angle(uint raw, int bits, int lsbExponent)
    {
        var max = (1 << (bits - 1)) - 1;
        var v = Signed(raw, bits) * (180.0 - (90.0 / (1 << lsbExponent))) / max;
        return v < 0 ? v + 360 : v;
    }

    private static int Signed(uint raw, int bits) => (int)(raw << (32 - bits)) >> (32 - bits);

    /// <summary>MSB-first bit reader over a few octets.</summary>
    private ref struct Bits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bit;

        public uint Read(int n)
        {
            uint v = 0;
            for (var i = 0; i < n; i++, _bit++)
            {
                v = (v << 1) | (uint)((_data[_bit >> 3] >> (7 - (_bit & 7))) & 1);
            }

            return v;
        }
    }
}
