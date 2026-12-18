using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FlexDecoder.Modes.Acars.Fans;

/// <summary>
/// Text for CPDLC messages: each element's standard text with its values filled in
/// ("CLIMB TO AND MAINTAIN FL350"), and a labelled tree of every field. Units and labels
/// follow libacars' text output.
/// </summary>
public static partial class CpdlcFormatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Integer formats: unit, multiplier and decimals.</summary>
    private static readonly Dictionary<string, (string Unit, double Scale, int Decimals)> Units = new()
    {
        ["FANSAltimeterEnglish"] = (" inHg", 0.01, 2),
        ["FANSAltimeterMetric"] = (" hPa", 0.1, 1),
        ["FANSAltitudeGNSSFeet"] = (" ft", 1, 0),
        ["FANSAltitudeFlightLevelMetric"] = (" m", 10, 0),
        ["Degrees"] = ("°", 1, 0),
        ["FANSDistanceOffsetNm"] = (" nm", 1, 0),
        ["FANSDistanceMetric"] = (" km", 1, 0),
        ["FANSFeetX10"] = (" ft", 10, 0),
        ["FANSFrequencyhf"] = (" kHz", 1, 0),
        ["FANSFrequencykHzToMHz"] = (" MHz", 0.001, 3),
        ["FANSDistanceEnglish"] = (" nm", 0.1, 1),
        ["FANSLegTime"] = (" min", 0.1, 1),
        ["FANSMeters"] = (" m", 1, 0),
        ["FANSTemperatureC"] = (" °C", 1, 0),
        ["FANSTemperatureF"] = (" °F", 1, 0),
        ["FANSWindSpeedEnglish"] = (" kt", 1, 0),
        ["FANSWindSpeedMetric"] = (" km/h", 1, 0),
        ["FANSRTATolerance"] = (" min", 0.1, 1),
        ["FANSSpeedEnglishX10"] = (" kt", 10, 0),
        ["FANSSpeedMetricX10"] = (" km/h", 10, 0),
        ["FANSSpeedMach"] = ("", 0.01, 2),
        ["FANSVerticalRateEnglish"] = (" ft/min", 100, 0),
        ["FANSVerticalRateMetric"] = (" m/min", 10, 0),
    };

    /// <summary>Every element's text, joined.</summary>
    public static string Summary(CpdlcMessage m, FansSchema? schema = null)
    {
        if (m.Error is not null)
        {
            return $"CPDLC {m.Error}";
        }

        if (m.IsEmpty)
        {
            return "(no CPDLC data)";
        }

        schema ??= FansSchema.Default;
        return string.Join(" / ", m.Elements.Select(e => ElementText(e, schema)));
    }

    /// <summary>An element's standard text with its values in place of the placeholders.</summary>
    public static string ElementText(CpdlcElement e, FansSchema? schema = null)
    {
        schema ??= FansSchema.Default;
        var template = e.Template.Replace("][", "] [", StringComparison.Ordinal);
        var placeholders = Placeholder().Matches(template);
        if (placeholders.Count == 0)
        {
            return template;
        }

        var args = Arguments(e.Value, placeholders.Count);
        var i = 0;
        var text = Placeholder().Replace(template, _ => i < args.Count ? Compact(args[i++], schema, true) : "?");
        if (i < args.Count)
        {
            text += " " + string.Join(" ", args.Skip(i).Select(a => Compact(a, schema, true)));
        }

        return MultipleSpaces().Replace(text, " ").Trim();
    }

    /// <summary>
    /// The values for a template's placeholders, in order. With one placeholder, the whole value.
    /// Otherwise a SEQUENCE or SEQUENCE OF gives one value per item ("BLOCK [altitude] TO
    /// [altitude]"), and an item that is itself a SEQUENCE OF is spread out while there are
    /// placeholders left ("CROSS [position] BETWEEN [altitude] AND [altitude]").
    /// </summary>
    private static List<AsnValue> Arguments(AsnValue v, int placeholders)
    {
        if (placeholders <= 1 || v.Type.Kind is not (AsnKind.Sequence or AsnKind.SequenceOf))
        {
            return [v];
        }

        var args = new List<AsnValue>(v.Items);
        for (var i = 0; i < args.Count && args.Count < placeholders; i++)
        {
            if (args[i].Type.Kind == AsnKind.SequenceOf && args[i].Items.Count > 1)
            {
                var items = args[i].Items;
                args.RemoveAt(i);
                args.InsertRange(i, items);
                i += items.Count - 1;
            }
        }

        return args;
    }

    /// <summary>Header and every element with its fields, one per line.</summary>
    public static string Details(CpdlcMessage m, FansSchema? schema = null)
    {
        schema ??= FansSchema.Default;
        var sb = new StringBuilder();
        sb.Append(m.Downlink ? "CPDLC downlink" : "CPDLC uplink");
        if (m.MessageId is { } id)
        {
            sb.Append(Inv, $", msg ID {id}");
        }

        if (m.ReferenceId is { } re)
        {
            sb.Append(Inv, $", ref {re}");
        }

        if (m.Timestamp is { } ts)
        {
            sb.Append(Inv, $", {ts:hh\\:mm\\:ss}");
        }

        sb.AppendLine();
        if (m.Error is not null)
        {
            sb.AppendLine($"  {m.Error}");
            return sb.ToString().TrimEnd();
        }

        foreach (var e in m.Elements)
        {
            sb.AppendLine($"  {ElementText(e, schema)}");
            if (e.Value.Type.Kind != AsnKind.Null)
            {
                Tree(sb, e.Value, schema, 2, null, root: true);
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>A short rendering of one value, used inside message text.</summary>
    public static string Compact(AsnValue v, FansSchema? schema = null) => Compact(v, schema ?? FansSchema.Default, false);

    /// <summary>
    /// <paramref name="inText"/>: for message text, so enumerations are upper case
    /// ("RIGHT", "CENTER") like the surrounding words.
    /// </summary>
    private static string Compact(AsnValue v, FansSchema schema, bool inText)
    {
        var format = schema.FormatOf(v.Type);
        var name = v.Type.Name;

        if (v.Type.Names.Contains("FANSAltitudeFlightLevel"))
        {
            return $"FL{v.Integer:000}";
        }

        switch (format?.Format)
        {
            case "FANSTime":
                return $"{v.Items[0].Integer:00}:{v.Items[1].Integer:00}";
            case "FANSTimestamp":
                return $"{v.Items[0].Integer:00}:{v.Items[1].Integer:00}:{v.Items[2].Integer:00}";
            case "FANSBeaconCode":
                return string.Concat(v.Items.Select(x => x.Integer.ToString(Inv)));
            case "FANSLatitude":
                return LatLon(v, 'N', 'S', 2);
            case "FANSLongitude":
                return LatLon(v, 'E', 'W', 3);
            case { } f when Units.TryGetValue(f, out var u):
                return string.Create(Inv, $"{(v.Integer * u.Scale).ToString("F" + u.Decimals, Inv)}{u.Unit}");
        }

        switch (v.Type.Kind)
        {
            case AsnKind.Integer:
                return v.Integer.ToString(Inv);
            case AsnKind.Enumerated:
                return inText ? Humanize(v.Text!).ToUpperInvariant() : Humanize(v.Text!);
            case AsnKind.Boolean:
                return v.Boolean ? "yes" : "no";
            case AsnKind.Null:
                return "";
            case AsnKind.Ia5String or AsnKind.NumericString:
                return v.Text!.Trim();
            case AsnKind.Choice:
                return Compact(v.Chosen!, schema, inText);
            case AsnKind.SequenceOf:
                return string.Join(" ", v.Items.Select(x => Compact(x, schema, inText)).Where(s => s.Length > 0));
            default:
                if (name == "FANSPositionReport")
                {
                    return PositionReport(v, schema);
                }

                return string.Join(" ", v.Items.Select(x => Compact(x, schema, inText)).Where(s => s.Length > 0));
        }
    }

    /// <summary>Position, time, level and next fix of a position report (dM48), for message text.</summary>
    private static string PositionReport(AsnValue v, FansSchema schema)
    {
        string? Part(string member) =>
            v.Items.FirstOrDefault(x => x.Member == member) is { } x ? Compact(x, schema, true) : null;

        var sb = new StringBuilder();
        sb.Append(Part("positioncurrent")).Append(" at ").Append(Part("timeatpositioncurrent"))
          .Append(' ').Append(Part("altitude"));
        if (Part("fixnext") is { } next)
        {
            sb.Append(", next ").Append(next);
            if (Part("timeetaatfixnext") is { } eta)
            {
                sb.Append(' ').Append(eta);
            }
        }

        return sb.ToString();
    }

    private static void Tree(StringBuilder sb, AsnValue v, FansSchema schema, int depth, string? labelOverride, bool root = false)
    {
        var format = schema.FormatOf(v.Type);
        // An element's own name ("dM48PositionReport") repeats its text, so its tree starts one level down.
        var label = root ? null : labelOverride ?? format?.Label ?? (v.Member.Length > 0 ? Humanize(v.Member) : null);
        var pad = new string(' ', depth * 2);
        var leaf = v.Type.Kind is not (AsnKind.Sequence or AsnKind.SequenceOf or AsnKind.Choice)
            || format?.Format is "FANSTime" or "FANSTimestamp" or "FANSBeaconCode" or "FANSLatitude" or "FANSLongitude";

        if (leaf)
        {
            sb.AppendLine(label is null ? $"{pad}{Compact(v, schema)}" : $"{pad}{label}: {Compact(v, schema)}");
            return;
        }

        if (v.Type.Kind == AsnKind.Choice)
        {
            // A choice adds no level of its own: show the alternative, keeping a label given to the choice.
            Tree(sb, v.Chosen!, schema, depth, root ? null : format?.Label, root);
            return;
        }

        var inner = depth;
        if (label is not null)
        {
            sb.AppendLine($"{pad}{label}:");
            inner++;
        }

        foreach (var c in v.Items)
        {
            Tree(sb, c, schema, inner, null);
        }
    }

    private static string LatLon(AsnValue v, char positive, char negative, int degreeDigits)
    {
        var degrees = v.Items[0].Integer;
        var minutes = v.Items.FirstOrDefault(x => x.Member == "minutesLatLon");
        var direction = v.Items.Last().Text;
        var hemisphere = direction is "south" or "west" ? negative : positive;
        var d = degrees.ToString(new string('0', degreeDigits), Inv);
        return minutes is null
            ? $"{d}°{hemisphere}"
            : string.Create(Inv, $"{d}°{minutes.Integer / 10.0:00.0}'{hemisphere}");
    }

    /// <summary>camelCase → "Camel case"; acronyms stay whole ("iCAOUnitName" → "ICAO Unit Name").</summary>
    internal static string Humanize(string name)
    {
        if (name.Length == 0)
        {
            return name;
        }

        var s = char.ToUpperInvariant(name[0]) + name[1..];
        var sb = new StringBuilder(s.Length + 8);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0 && char.IsUpper(c)
                && (char.IsLower(s[i - 1]) || char.IsDigit(s[i - 1])
                    || (char.IsUpper(s[i - 1]) && i + 1 < s.Length && char.IsLower(s[i + 1]))))
            {
                sb.Append(' ');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    [GeneratedRegex(" {2,}")]
    private static partial Regex MultipleSpaces();

    [GeneratedRegex(@"\[[a-z0-9 ]+\]")]
    private static partial Regex Placeholder();
}
