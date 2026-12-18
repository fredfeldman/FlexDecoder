using System.Globalization;
using System.Text;
using FlexDecoder.Modes.Acars.Fans;

namespace FlexDecoder.Modes.Acars;

/// <summary>Decodes the applications ACARS carries, by label and text.</summary>
public static class AcarsApplications
{
    /// <summary>
    /// The ARINC 622 message (ADS-C or CPDLC) in an ACARS message's text, or null.
    /// <paramref name="text"/> is the text after any downlink message number and flight ID.
    /// </summary>
    public static Arinc622Message? Decode(string label, string text, bool downlink)
    {
        if (!Arinc622.IsArinc622Label(label) || string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            return Arinc622.Parse(Arinc622.StripSublabelAndMfi(label, text, downlink), downlink);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>Text for ARINC 622 messages and the ADS-C or CPDLC they carry.</summary>
public static class Arinc622Formatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Summary(Arinc622Message m)
    {
        var body = m.Adsc is { } a ? Summary(a)
            : m.Cpdlc is { } c ? CpdlcFormatter.Summary(c)
            : "";
        var crc = m.CrcOk ? "" : " (CRC bad)";
        return body.Length == 0 ? $"{m.ImiText} {m.GroundAddress}{crc}" : $"{m.ImiText} {m.GroundAddress}: {body}{crc}";
    }

    public static string Summary(AdscMessage m)
    {
        var parts = new List<string>();
        foreach (var tag in m.Tags)
        {
            parts.Add(tag switch
            {
                AdscBasicReport r => $"{(r.Tag == 7 ? "" : r.Name + " ")}{Position(r.Latitude, r.Longitude)} {Altitude(r.AltitudeFt)} at :{Minutes(r.SecondsPastHour)}",
                AdscFlightId f => f.Id,
                AdscReferenceData { Earth: true } e => string.Create(Inv, $"track {e.Direction:0}° {e.Speed:0} kt"),
                AdscReferenceData air => string.Create(Inv, $"heading {air.Direction:0}° M{air.Speed:0.000}"),
                AdscMeteo w => string.Create(Inv, $"wind {w.WindDirection:000}°/{w.WindSpeedKt:0} kt {w.TemperatureC:0} °C"),
                AdscPredictedRoute p => $"next {Position(p.NextLatitude, p.NextLongitude)}",
                AdscContractRequest c => $"{c.Name} {c.ContractNumber}",
                AdscNack n => $"NACK {n.ReasonText}",
                AdscDisconnect d => $"disconnect: {d.ReasonText}",
                AdscAirframeId id => $"ICAO {id.IcaoAddress:X6}",
                _ => tag.Name,
            });
        }

        if (m.Error is not null)
        {
            parts.Add($"({m.Error})");
        }

        return string.Join(", ", parts);
    }

    public static string Details(Arinc622Message m)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{m.ImiText}, ground {m.GroundAddress}, aircraft {m.Tail}{(m.CrcOk ? "" : ", CRC bad")}");
        if (m.Cpdlc is { } c)
        {
            foreach (var line in CpdlcFormatter.Details(c).Split('\n'))
            {
                sb.AppendLine("  " + line.TrimEnd());
            }
        }

        if (m.Adsc is { } a)
        {
            foreach (var tag in a.Tags)
            {
                AppendTag(sb, tag);
            }

            if (a.Error is not null)
            {
                sb.AppendLine($"  {a.Error}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendTag(StringBuilder sb, AdscTag tag)
    {
        sb.AppendLine($"  {tag.Name}:");
        switch (tag)
        {
            case AdscBasicReport r:
                sb.AppendLine($"    {Position(r.Latitude, r.Longitude)}, {Altitude(r.AltitudeFt)}, {r.SecondsPastHour.ToString("0.###", Inv)} s past the hour");
                sb.AppendLine($"    Accuracy {r.AccuracyText}, NAV redundancy {(r.NavRedundancy ? "OK" : "failed")}, TCAS {(r.TcasHealthy ? "OK" : "failed")}");
                break;
            case AdscFlightId f:
                sb.AppendLine($"    {f.Id}");
                break;
            case AdscPredictedRoute p:
                sb.AppendLine($"    Next {Position(p.NextLatitude, p.NextLongitude)} {Altitude(p.NextAltitudeFt)} in {p.NextEtaSeconds} s");
                sb.AppendLine($"    Then {Position(p.NextNextLatitude, p.NextNextLongitude)} {Altitude(p.NextNextAltitudeFt)}");
                break;
            case AdscReferenceData e:
                sb.AppendLine(e.Earth
                    ? string.Create(Inv, $"    True track {e.Direction:0.0}°{(e.DirectionValid ? "" : " (invalid)")}, ground speed {e.Speed:0.0} kt, vertical {e.VerticalRateFtMin} ft/min")
                    : string.Create(Inv, $"    True heading {e.Direction:0.0}°{(e.DirectionValid ? "" : " (invalid)")}, Mach {e.Speed:0.0000}, vertical {e.VerticalRateFtMin} ft/min"));
                break;
            case AdscMeteo w:
                sb.AppendLine(string.Create(Inv, $"    Wind {w.WindDirection:0.0}°{(w.WindDirectionValid ? "" : " (invalid)")} {w.WindSpeedKt:0.0} kt, temperature {w.TemperatureC:0.00} °C"));
                break;
            case AdscAirframeId id:
                sb.AppendLine($"    ICAO {id.IcaoAddress:X6}");
                break;
            case AdscIntermediateProjection ip:
                sb.AppendLine(string.Create(Inv, $"    {ip.DistanceNm:0.0} nm, track {ip.Track:0.0}°, {Altitude(ip.AltitudeFt)}, in {ip.EtaSeconds} s"));
                break;
            case AdscFixedProjection fp:
                sb.AppendLine($"    {Position(fp.Latitude, fp.Longitude)} {Altitude(fp.AltitudeFt)} in {fp.EtaSeconds} s");
                break;
            case AdscContractRequest c:
                sb.AppendLine($"    Contract {c.ContractNumber}");
                foreach (var g in c.Groups)
                {
                    sb.AppendLine($"    {g.Text}");
                }

                break;
            case AdscNack n:
                sb.AppendLine($"    Contract {n.ContractNumber}: {n.ReasonText}{(n.ExtendedData is { } x ? $" ({x})" : "")}");
                break;
            case AdscNoncompliance nc:
                sb.AppendLine($"    Contract {nc.ContractNumber}");
                foreach (var (t, unrecognized, whole, parameters) in nc.Groups)
                {
                    sb.AppendLine($"    Tag {t}: {(unrecognized ? "unrecognized" : whole ? "group unavailable" : "parameters " + string.Join(", ", parameters))}");
                }

                break;
            case AdscSimpleTag { ContractNumber: { } cn }:
                sb.AppendLine($"    Contract {cn}");
                break;
            case AdscDisconnect d:
                sb.AppendLine($"    {d.ReasonText}");
                break;
        }
    }

    public static string Position(double lat, double lon) =>
        string.Create(Inv, $"{Math.Abs(lat):0.000}°{(lat < 0 ? 'S' : 'N')} {Math.Abs(lon):0.000}°{(lon < 0 ? 'W' : 'E')}");

    private static string Altitude(int ft) => ft >= 18_000 && ft % 100 == 0 ? $"FL{ft / 100}" : $"{ft} ft";

    private static string Minutes(double secondsPastHour)
    {
        var t = TimeSpan.FromSeconds(secondsPastHour);
        return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
    }
}
