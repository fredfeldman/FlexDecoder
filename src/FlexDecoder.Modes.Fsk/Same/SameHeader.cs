using System.Globalization;
using System.Text.RegularExpressions;

namespace FlexDecoder.Modes.Fsk.Same;

/// <summary>
/// Specific Area Message Encoding (47 CFR 11.31), the digital header of NOAA Weather Radio and the
/// Emergency Alert System: AFSK at 520.83 bit/s, mark 2083.3 Hz, space 1562.5 Hz, each bit 1.92 ms.
/// A message is a preamble of sixteen 0xAB bytes and the header
/// "ZCZC-ORG-EEE-PSSCCC-…+TTTT-JJJHHMM-LLLLLLLL-", sent three times a second apart; then the
/// attention signal (853 + 960 Hz for EAS, 1050 Hz on NWR), the voice message, and the end of
/// message, preamble and "NNNN", also three times. Characters are 7-bit ASCII in 8-bit bytes,
/// least significant bit first.
/// </summary>
public static class SameSignal
{
    public const double Baud = 520.83;
    public const double MarkHz = 2083.3;
    public const double SpaceHz = 1562.5;
    public const double CentreHz = (MarkHz + SpaceHz) / 2;
    public const double ShiftHz = MarkHz - SpaceHz;
    public const byte PreambleByte = 0xAB;
    public const int PreambleBytes = 16;

    /// <summary>At most this many location codes in one header.</summary>
    public const int MaxLocations = 31;

    /// <summary>The longest header: "ZCZC-ORG-EEE-", 31 locations joined by '-', "+TTTT-JJJHHMM-LLLLLLLL-".</summary>
    public const int MaxHeaderLength = 13 + (MaxLocations * 7) - 1 + 23;
}

/// <summary>One area: county subdivision (0 = all), state FIPS code and county FIPS code (000 = the whole state).</summary>
public sealed record SameLocation(int Part, int State, int County)
{
    public string Code => $"{Part}{State:00}{County:000}";

    private static readonly string[] Parts = ["", "northwest", "north", "northeast", "west", "central", "east", "southwest", "south", "southeast"];

    /// <summary>E.g. "Texas, county 029, northwest part" or "Oklahoma (whole state)".</summary>
    public string Describe()
    {
        var state = SameCodes.StateName(State);
        var where = County == 0 ? $"{state} (whole state)" : $"{state}, county {County:000}";
        return Part is > 0 and < 10 ? $"{where}, {Parts[Part]} part" : Part >= 10 ? $"{where}, part {Part}" : where;
    }
}

/// <summary>A decoded SAME header.</summary>
public sealed partial record SameHeader(string Text, string Originator, string Event, IReadOnlyList<SameLocation> Locations,
    TimeSpan Purge, int IssuedDay, int IssuedHour, int IssuedMinute, string Station)
{
    public string OriginatorName => SameCodes.OriginatorName(Originator);

    public string EventName => SameCodes.EventName(Event);

    /// <summary>When the message was first released (UTC), in the year of <paramref name="heard"/> (or the year before, near New Year).</summary>
    public DateTimeOffset Issued(DateTimeOffset heard)
    {
        var utc = heard.ToUniversalTime();
        var year = utc.Year;
        if (IssuedDay > utc.DayOfYear + 1)
        {
            year--;
        }

        var day = Math.Clamp(IssuedDay, 1, DateTime.IsLeapYear(year) ? 366 : 365);
        return new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero).AddDays(day - 1).AddHours(IssuedHour).AddMinutes(IssuedMinute);
    }

    [GeneratedRegex(@"^ZCZC-(?<org>[A-Z]{3})-(?<event>[A-Z0-9]{3})-(?<loc>[0-9]{6}(?:-[0-9]{6}){0,30})\+(?<purge>[0-9]{4})-(?<day>[0-9]{3})(?<hh>[0-9]{2})(?<mm>[0-9]{2})-(?<station>[ -,./-~]{1,8})-$")]
    private static partial Regex Format();

    /// <summary>Parses a header from "ZCZC" to its last '-'; null if it does not follow the format.</summary>
    public static SameHeader? Parse(string text)
    {
        var m = Format().Match(text);
        if (!m.Success)
        {
            return null;
        }

        var hh = int.Parse(m.Groups["hh"].Value, CultureInfo.InvariantCulture);
        var mm = int.Parse(m.Groups["mm"].Value, CultureInfo.InvariantCulture);
        var day = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
        var purge = m.Groups["purge"].Value;
        var purgeH = int.Parse(purge[..2], CultureInfo.InvariantCulture);
        var purgeM = int.Parse(purge[2..], CultureInfo.InvariantCulture);
        if (hh > 23 || mm > 59 || day is < 1 or > 366 || purgeM > 59)
        {
            return null;
        }

        var locations = m.Groups["loc"].Value.Split('-').Select(c => new SameLocation(
            c[0] - '0',
            int.Parse(c.AsSpan(1, 2), CultureInfo.InvariantCulture),
            int.Parse(c.AsSpan(3, 3), CultureInfo.InvariantCulture))).ToList();
        return new SameHeader(text, m.Groups["org"].Value, m.Groups["event"].Value, locations,
            new TimeSpan(purgeH, purgeM, 0), day, hh, mm, m.Groups["station"].Value);
    }

    /// <summary>Builds a header's text.</summary>
    public static string Format(string originator, string eventCode, IEnumerable<string> locations, TimeSpan purge, int day, int hour, int minute, string station) =>
        $"ZCZC-{originator}-{eventCode}-{string.Join('-', locations)}+{(int)purge.TotalHours:00}{purge.Minutes:00}-{day:000}{hour:00}{minute:00}-{station}-";
}

/// <summary>Names for the codes of 47 CFR 11.31 and the NWS NWR-SAME event list.</summary>
public static class SameCodes
{
    private static readonly Dictionary<string, string> Originators = new()
    {
        ["EAS"] = "EAS Participant",
        ["CIV"] = "Civil authorities",
        ["WXR"] = "National Weather Service",
        ["PEP"] = "United States Government",
    };

    /// <summary>47 CFR 11.31(e) (amended through January 2026), plus SQW from the NWS list.</summary>
    private static readonly Dictionary<string, string> Events = new()
    {
        ["EAN"] = "Emergency Action Notification",
        ["NIC"] = "National Information Center",
        ["NPT"] = "National Periodic Test",
        ["RMT"] = "Required Monthly Test",
        ["RWT"] = "Required Weekly Test",
        ["ADR"] = "Administrative Message",
        ["AVW"] = "Avalanche Warning",
        ["AVA"] = "Avalanche Watch",
        ["BZW"] = "Blizzard Warning",
        ["BLU"] = "Blue Alert",
        ["CAE"] = "Child Abduction Emergency",
        ["CDW"] = "Civil Danger Warning",
        ["CEM"] = "Civil Emergency Message",
        ["CFW"] = "Coastal Flood Warning",
        ["CFA"] = "Coastal Flood Watch",
        ["DSW"] = "Dust Storm Warning",
        ["EQW"] = "Earthquake Warning",
        ["EVI"] = "Evacuation Immediate",
        ["EWW"] = "Extreme Wind Warning",
        ["FRW"] = "Fire Warning",
        ["FFW"] = "Flash Flood Warning",
        ["FFA"] = "Flash Flood Watch",
        ["FFS"] = "Flash Flood Statement",
        ["FLW"] = "Flood Warning",
        ["FLA"] = "Flood Watch",
        ["FLS"] = "Flood Statement",
        ["HMW"] = "Hazardous Materials Warning",
        ["HWW"] = "High Wind Warning",
        ["HWA"] = "High Wind Watch",
        ["HUW"] = "Hurricane Warning",
        ["HUA"] = "Hurricane Watch",
        ["HLS"] = "Hurricane Statement",
        ["LEW"] = "Law Enforcement Warning",
        ["LAE"] = "Local Area Emergency",
        ["MEP"] = "Missing and Endangered Persons",
        ["NMN"] = "Network Message Notification",
        ["TOE"] = "911 Telephone Outage Emergency",
        ["NUW"] = "Nuclear Power Plant Warning",
        ["DMO"] = "Practice/Demo Warning",
        ["RHW"] = "Radiological Hazard Warning",
        ["SVR"] = "Severe Thunderstorm Warning",
        ["SVA"] = "Severe Thunderstorm Watch",
        ["SVS"] = "Severe Weather Statement",
        ["SPW"] = "Shelter in Place Warning",
        ["SMW"] = "Special Marine Warning",
        ["SPS"] = "Special Weather Statement",
        ["SQW"] = "Snow Squall Warning",
        ["SSA"] = "Storm Surge Watch",
        ["SSW"] = "Storm Surge Warning",
        ["TOR"] = "Tornado Warning",
        ["TOA"] = "Tornado Watch",
        ["TRW"] = "Tropical Storm Warning",
        ["TRA"] = "Tropical Storm Watch",
        ["TSW"] = "Tsunami Warning",
        ["TSA"] = "Tsunami Watch",
        ["VOW"] = "Volcano Warning",
        ["WSW"] = "Winter Storm Warning",
        ["WSA"] = "Winter Storm Watch",
    };

    /// <summary>US state and territory FIPS codes.</summary>
    private static readonly Dictionary<int, string> States = new()
    {
        [1] = "Alabama", [2] = "Alaska", [4] = "Arizona", [5] = "Arkansas", [6] = "California", [8] = "Colorado",
        [9] = "Connecticut", [10] = "Delaware", [11] = "District of Columbia", [12] = "Florida", [13] = "Georgia",
        [15] = "Hawaii", [16] = "Idaho", [17] = "Illinois", [18] = "Indiana", [19] = "Iowa", [20] = "Kansas",
        [21] = "Kentucky", [22] = "Louisiana", [23] = "Maine", [24] = "Maryland", [25] = "Massachusetts",
        [26] = "Michigan", [27] = "Minnesota", [28] = "Mississippi", [29] = "Missouri", [30] = "Montana",
        [31] = "Nebraska", [32] = "Nevada", [33] = "New Hampshire", [34] = "New Jersey", [35] = "New Mexico",
        [36] = "New York", [37] = "North Carolina", [38] = "North Dakota", [39] = "Ohio", [40] = "Oklahoma",
        [41] = "Oregon", [42] = "Pennsylvania", [44] = "Rhode Island", [45] = "South Carolina", [46] = "South Dakota",
        [47] = "Tennessee", [48] = "Texas", [49] = "Utah", [50] = "Vermont", [51] = "Virginia", [53] = "Washington",
        [54] = "West Virginia", [55] = "Wisconsin", [56] = "Wyoming", [60] = "American Samoa", [66] = "Guam",
        [69] = "Northern Mariana Islands", [72] = "Puerto Rico", [78] = "U.S. Virgin Islands",
    };

    public static string OriginatorName(string code) => Originators.TryGetValue(code, out var n) ? n : "Unknown originator";

    /// <summary>The event's name; an unlisted code is described by its last letter (W warning, A watch, E emergency, S statement).</summary>
    public static string EventName(string code) => Events.TryGetValue(code, out var n) ? n : code.Length == 3
        ? code[2] switch
        {
            'W' => "Unlisted warning",
            'A' => "Unlisted watch",
            'E' => "Unlisted emergency",
            'S' => "Unlisted statement",
            _ => "Unlisted event",
        }
        : "Unlisted event";

    public static bool IsKnownEvent(string code) => Events.ContainsKey(code);

    public static string StateName(int fips) => States.TryGetValue(fips, out var n) ? n : $"area {fips:00}";
}

/// <summary>Builds SAME audio and FM I/Q, for tests and the simulator.</summary>
public static class SameEncoder
{
    /// <summary>One burst: preamble then the characters, each least significant bit first (true = mark).</summary>
    public static List<bool> Bits(string text)
    {
        var bits = new List<bool>();
        for (var k = 0; k < SameSignal.PreambleBytes; k++)
        {
            AddByte(bits, SameSignal.PreambleByte);
        }

        foreach (var c in text)
        {
            AddByte(bits, (byte)(c & 0x7F));
        }

        return bits;
    }

    private static void AddByte(List<bool> bits, byte b)
    {
        for (var i = 0; i < 8; i++)
        {
            bits.Add(((b >> i) & 1) != 0);
        }
    }

    /// <summary>
    /// A whole message's audio: header three times a second apart, optionally the 1050 Hz NWR
    /// tone, voice-band filler, then the end of message three times. Unit amplitude tones.
    /// </summary>
    public static float[] Audio(string header, double sampleRate, double toneSeconds = 0, double messageSeconds = 0, bool endOfMessage = true,
        double clockErrorPpm = 0, int bursts = 3)
    {
        var audio = new List<float>();
        double phase = 0;
        void Silence(double seconds) => audio.AddRange(new float[(int)(seconds * sampleRate)]);
        void Burst(string text)
        {
            var bits = Bits(text);
            var samplesPerBit = sampleRate / (SameSignal.Baud * (1 + (clockErrorPpm * 1e-6)));
            var n = (int)Math.Ceiling(bits.Count * samplesPerBit);
            for (var i = 0; i < n; i++)
            {
                var hz = bits[Math.Min(bits.Count - 1, (int)(i / samplesPerBit))] ? SameSignal.MarkHz : SameSignal.SpaceHz;
                phase += 2 * Math.PI * hz / sampleRate;
                audio.Add((float)Math.Sin(phase));
            }
        }

        for (var k = 0; k < bursts; k++)
        {
            Burst(header);
            Silence(1);
        }

        for (var i = 0; i < (int)(toneSeconds * sampleRate); i++)
        {
            audio.Add((float)(0.8 * Math.Sin(2 * Math.PI * 1050 * i / sampleRate)));
        }

        if (toneSeconds > 0)
        {
            Silence(1);
        }

        var random = new Random(1);
        for (var i = 0; i < (int)(messageSeconds * sampleRate); i++)
        {
            // Speech-like filler: a few wandering tones.
            var t = i / sampleRate;
            audio.Add((float)(0.3 * (Math.Sin(2 * Math.PI * (300 + (80 * Math.Sin(t * 3))) * t) + Math.Sin(2 * Math.PI * 900 * t) * Math.Sin(t * 7)) + (0.05 * (random.NextDouble() - 0.5))));
        }

        if (messageSeconds > 0)
        {
            Silence(1);
        }

        if (endOfMessage)
        {
            for (var k = 0; k < 3; k++)
            {
                Burst("NNNN");
                Silence(1);
            }
        }

        return [.. audio];
    }

    /// <summary>Audio frequency-modulated onto a carrier: interleaved I/Q, unit amplitude.</summary>
    public static float[] Fm(ReadOnlySpan<float> audio, double sampleRate, double deviationHz = 3_000, double carrierHz = 0)
    {
        var iq = new float[audio.Length * 2];
        double phase = 0;
        for (var i = 0; i < audio.Length; i++)
        {
            phase += 2 * Math.PI * ((deviationHz * audio[i]) + carrierHz) / sampleRate;
            phase = Math.IEEERemainder(phase, 2 * Math.PI);
            iq[2 * i] = (float)Math.Cos(phase);
            iq[(2 * i) + 1] = (float)Math.Sin(phase);
        }

        return iq;
    }
}
