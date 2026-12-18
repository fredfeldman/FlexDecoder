using System.Globalization;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Core.Frequencies;

/// <summary>
/// Where the receiver is, by ITU Radio Regulations region: many VHF and UHF channels (APRS, ACARS,
/// pagers, NOAA Weather Radio) are used in one region only.
/// </summary>
public enum RadioRegion
{
    /// <summary>No region chosen: every listed channel is used.</summary>
    All,

    /// <summary>ITU Region 2: North, Central and South America, the Caribbean, Greenland.</summary>
    Americas,

    /// <summary>ITU Region 1: Europe, Africa, the Middle East, Russia and Mongolia.</summary>
    EuropeAfrica,

    /// <summary>ITU Region 3: Iran eastwards through South, East and South-East Asia, and Oceania.</summary>
    AsiaPacific,
}

/// <summary>Region names, the region of a country, and which frequencies a region uses.</summary>
public static class RadioRegions
{
    private static readonly HashSet<string> Americas =
    [
        "AG", "AI", "AR", "AW", "BB", "BL", "BM", "BO", "BQ", "BR", "BS", "BZ", "CA", "CL", "CO", "CR", "CU", "CW", "DM", "DO",
        "EC", "FK", "GD", "GF", "GL", "GP", "GT", "GY", "HN", "HT", "JM", "KN", "KY", "LC", "MF", "MQ", "MS", "MX", "NI", "PA",
        "PE", "PM", "PR", "PY", "SR", "SV", "SX", "TC", "TT", "US", "UY", "VC", "VE", "VG", "VI",
    ];

    private static readonly HashSet<string> AsiaPacific =
    [
        "AF", "AS", "AU", "BD", "BN", "BT", "CC", "CK", "CN", "CX", "FJ", "FM", "GU", "HK", "ID", "IN", "IO", "IR", "JP", "KH",
        "KI", "KP", "KR", "LA", "LK", "MH", "MM", "MO", "MP", "MV", "MY", "NC", "NF", "NP", "NR", "NU", "NZ", "PF", "PG", "PH",
        "PK", "PN", "PW", "SB", "SG", "TH", "TK", "TL", "TO", "TV", "TW", "UM", "VN", "VU", "WF", "WS",
    ];

    private static readonly Lazy<RadioRegion> Windows = new(() =>
    {
        try
        {
            return FromCountry(RegionInfo.CurrentRegion.TwoLetterISORegionName);
        }
        catch (ArgumentException)
        {
            return RadioRegion.All;
        }
    });

    /// <summary>The region of an ISO 3166 two-letter country code; <see cref="RadioRegion.All"/> when it is not one.</summary>
    public static RadioRegion FromCountry(string? iso2)
    {
        if (iso2 is not { Length: 2 } || !char.IsAsciiLetter(iso2[0]) || !char.IsAsciiLetter(iso2[1]))
        {
            return RadioRegion.All;
        }

        var code = iso2.ToUpperInvariant();
        return code switch
        {
            // Invariant culture and "unknown".
            "IV" or "ZZ" or "XX" => RadioRegion.All,
            _ when Americas.Contains(code) => RadioRegion.Americas,
            _ when AsiaPacific.Contains(code) => RadioRegion.AsiaPacific,
            _ => RadioRegion.EuropeAfrica,
        };
    }

    /// <summary>The region of the country set in Windows.</summary>
    public static RadioRegion FromWindows => Windows.Value;

    /// <summary>The region in use: the one chosen in settings, or else the one from Windows.</summary>
    public static RadioRegion Resolve(RadioRegion? chosen) => chosen ?? FromWindows;

    /// <summary>The region in use for these settings.</summary>
    public static RadioRegion Of(AppSettings settings) => Resolve(settings.Region);

    public static string Name(RadioRegion region) => region switch
    {
        RadioRegion.Americas => "Americas",
        RadioRegion.EuropeAfrica => "Europe, Africa and the Middle East",
        RadioRegion.AsiaPacific => "Asia-Pacific",
        _ => "All regions",
    };

    /// <summary>Whether a frequency is used in a region: entries with no regions are used everywhere.</summary>
    public static bool UsedIn(this KnownFrequency frequency, RadioRegion region) =>
        region == RadioRegion.All || frequency.Regions is null || frequency.Regions.Contains(region);

    /// <summary>
    /// A mode's automatic channels: its frequencies in the database used in <paramref name="region"/>,
    /// published frequencies (or signal centres), each once, ascending.
    /// </summary>
    public static IReadOnlyList<double> AutoChannels(this IFrequencyDatabase frequencies, string modeId, RadioRegion region, bool centres = false) =>
        [.. frequencies.All.Where(f => f.ModeId == modeId && f.UsedIn(region)).Select(f => centres ? f.CentreHz : f.FrequencyHz).Distinct().Order()];

    /// <summary>A mode's automatic channels in the region these settings use.</summary>
    public static IReadOnlyList<double> AutoChannels(this IFrequencyDatabase frequencies, string modeId, AppSettings settings, bool centres = false) =>
        frequencies.AutoChannels(modeId, Of(settings), centres);
}
