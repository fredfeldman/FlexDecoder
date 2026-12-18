using FlexDecoder.Modes.Acars;
using System.Globalization;
using System.Text;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>Plain-text summaries and details of parsed PDUs.</summary>
/// <param name="stationName">Ground-station name by ID, or null if unknown.</param>
/// <param name="stationFrequencyKhz">A station's system-table frequency by (station ID, index), or null.</param>
public sealed class HfdlPduFormatter(
    Func<int, string?>? stationName = null,
    Func<int, int, double?>? stationFrequencyKhz = null)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public string Station(int id) => stationName?.Invoke(id) is { } name ? $"{name} ({id})" : $"GS {id}";

    /// <summary>One line: what the burst carried.</summary>
    public string Summary(HfdlPdu pdu) => pdu switch
    {
        HfdlSquitter s => $"Squitter from {Station(s.GroundStationId)}, frame {s.FrameIndex}, table v{s.SystemTableVersion}"
            + (s.ChangeNote != HfdlChangeNote.None ? $", {s.ChangeNote}" : ""),
        HfdlMpdu m when m.Downlink => $"From aircraft {m.AircraftIds[0]} to {Station(m.GroundStationId)}: {LpduSummaries(m)}",
        HfdlMpdu m => $"From {Station(m.GroundStationId)} to aircraft {string.Join(", ", m.AircraftIds)}: {LpduSummaries(m)}",
        _ => pdu.GetType().Name,
    };

    public string Summary(HfdlLpdu lpdu)
    {
        if (!lpdu.CrcOk)
        {
            return "LPDU (CRC bad)";
        }

        var head = lpdu.Type switch
        {
            HfdlLpduType.UnnumberedData or HfdlLpduType.UnnumberedAckedData => null,
            HfdlLpduType.LogonConfirm or HfdlLpduType.LogonResumeConfirm =>
                $"{lpdu.TypeName} {Icao(lpdu.IcaoAddress)} → ID {lpdu.AssignedAircraftId}",
            HfdlLpduType.LogonDenied or HfdlLpduType.LogoffRequest =>
                $"{lpdu.TypeName} {Icao(lpdu.IcaoAddress)} ({lpdu.ReasonText})",
            _ when lpdu.IcaoAddress is not null => $"{lpdu.TypeName} {Icao(lpdu.IcaoAddress)}",
            _ => lpdu.TypeName,
        };
        var body = lpdu.Network is { } n ? Summary(n) : null;
        return head is null ? body ?? lpdu.TypeName : body is null ? head : $"{head}; {body}";
    }

    public string Summary(HfnPdu pdu) => pdu switch
    {
        HfnPerformanceData p => $"Performance {p.FlightId} {Position(p.Position)}",
        HfnFrequencyData f => $"Frequency data {f.FlightId} {Position(f.Position)}, hears {f.Stations.Count(s => s.HeardMask != 0)} station(s)",
        HfnSystemTable t => $"System table v{t.Version} part {t.PartNumber + 1}/{t.PartCount}",
        HfnSystemTableRequest => "System table request",
        HfnDelayedEcho => "Delayed echo",
        HfnEnvelopedData { Acars: { } a } => Summary(a),
        HfnEnvelopedData e => $"Enveloped data, {e.Payload.Length} octets",
        HfnUnknown u => $"HFNPDU 0x{u.RawType:X2}, {u.Payload.Length} octets",
        _ => pdu.GetType().Name,
    };

    public static string Summary(AcarsMessage a)
    {
        var sb = new StringBuilder("ACARS ").Append(a.Tail);
        if (!string.IsNullOrWhiteSpace(a.FlightId))
        {
            sb.Append(' ').Append(a.FlightId.Trim());
        }

        sb.Append(" label ").Append(a.Label);
        if (a.DecodeApplication() is { } app)
        {
            sb.Append(": ").Append(OneLine(Arinc622Formatter.Summary(app), 160));
        }
        else if (a.DecodeMiam() is { } miam)
        {
            sb.Append(": ").Append(OneLine(MiamFormatter.Summary(miam), 160));
        }
        else if (a.Text.Length > 0)
        {
            sb.Append(": ").Append(OneLine(a.Text, 80));
        }

        if (!a.CrcOk)
        {
            sb.Append(" (BCS bad)");
        }
        else if (!a.FinalBlock)
        {
            sb.Append(" (part, more blocks follow)");
        }
        else if (a.EarlierBlocksMissing)
        {
            sb.Append(" (earlier blocks missing)");
        }
        else if (a.Blocks > 1)
        {
            sb.Append(Inv, $" ({a.Blocks} blocks)");
        }

        return sb.ToString();
    }

    /// <summary>Several lines, one field per line.</summary>
    public string Details(HfdlPdu pdu)
    {
        var sb = new StringBuilder();
        switch (pdu)
        {
            case HfdlSquitter s:
                sb.AppendLine($"Squitter from {Station(s.GroundStationId)}");
                sb.AppendLine($"  Frame {s.FrameIndex} offset {s.FrameOffset}, system table v{s.SystemTableVersion}, min priority {s.MinPriority}");
                sb.AppendLine($"  Version {s.Version}, RLS {(s.RlsInUse ? "yes" : "no")}, ISO 8208 {(s.Iso8208Supported ? "yes" : "no")}, change: {s.ChangeNote}");
                foreach (var gs in s.Stations)
                {
                    sb.AppendLine($"  {Station(gs.Id)}{(gs.UtcSync ? ", UTC sync" : "")}: in use {Frequencies(gs.Id, gs.FrequencyMask)}");
                }

                break;
            case HfdlMpdu m:
                sb.AppendLine(m.Downlink
                    ? $"Downlink from aircraft {m.AircraftIds[0]} to {Station(m.GroundStationId)}"
                    : $"Uplink from {Station(m.GroundStationId)} to aircraft {string.Join(", ", m.AircraftIds)}");
                foreach (var l in m.Lpdus)
                {
                    AppendLpdu(sb, l);
                }

                if (m.Truncated)
                {
                    sb.AppendLine("  (LPDUs run past the end of the burst)");
                }

                break;
        }

        return sb.ToString().TrimEnd();
    }

    private void AppendLpdu(StringBuilder sb, HfdlLpdu l)
    {
        sb.AppendLine($"  Aircraft {l.AircraftId}: {(l.CrcOk ? l.TypeName : "LPDU with bad CRC")}"
            + (l.IcaoAddress is { } icao ? $", ICAO {icao:X6}" : "")
            + (l.AssignedAircraftId is { } id ? $", assigned ID {id}" : "")
            + (l.ReasonText is { } why ? $", {why}" : ""));
        switch (l.Network)
        {
            case HfnPerformanceData p:
                sb.AppendLine($"    Performance data: flight {p.FlightId}, {Position(p.Position)}, leg {p.FlightLeg}");
                sb.AppendLine($"    Via {Station(p.GroundStationId)} on {Frequency(p.GroundStationId, p.FrequencyIndex)}; {p.FrequencyChangeText}");
                sb.AppendLine($"    MPDUs rx {p.MpdusReceived.Total} (errors {p.MpdusReceivedWithErrors.Total}), tx {p.MpdusSent.Total}, delivered {p.MpdusDelivered.Total}; squitters {p.SpdusReceived} (errors {p.SpdusReceivedWithErrors})");
                break;
            case HfnFrequencyData f:
                sb.AppendLine($"    Frequency data: flight {f.FlightId}, {Position(f.Position)}");
                foreach (var s in f.Stations)
                {
                    sb.AppendLine($"    {Station(s.GroundStationId)}: hears {Frequencies(s.GroundStationId, s.HeardMask)}, listening {Frequencies(s.GroundStationId, s.ListeningMask)}");
                }

                break;
            case HfnEnvelopedData { Acars: { } a }:
                sb.AppendLine($"    ACARS mode {a.Mode}, reg {a.Tail}, ack {Printable(a.Ack)}, label {a.Label}, block {Printable(a.BlockId)}"
                    + (a.MessageNumber is { } num ? $", msg {num}" : "")
                    + (a.FlightId is { } fl ? $", flight {fl.Trim()}" : "")
                    + (a.CrcOk ? "" : ", BCS bad")
                    + (a.FinalBlock ? "" : ", more blocks follow")
                    + (a.Blocks > 1 ? $", joined from {a.Blocks} blocks" : "")
                    + (a.EarlierBlocksMissing ? ", earlier blocks missing" : ""));
                if (a.Text.Length > 0)
                {
                    foreach (var line in a.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        sb.AppendLine($"      {line}");
                    }
                }

                var decoded = a.DecodeApplication() is { } app ? Arinc622Formatter.Details(app)
                    : a.DecodeMiam() is { } miam ? MiamFormatter.Details(miam, a.IsDownlink)
                    : null;
                if (decoded is not null)
                {
                    foreach (var line in decoded.Split('\n'))
                    {
                        sb.AppendLine($"      {line.TrimEnd('\r')}");
                    }
                }

                break;
            case { } n:
                sb.AppendLine($"    {Summary(n)}");
                break;
        }
    }

    public static string Icao(uint? address) => address is { } a ? a.ToString("X6", Inv) : "?";

    public static string Position(HfdlAircraftPosition p) =>
        string.Create(Inv, $"{Math.Abs(p.Latitude):0.000}°{(p.Latitude < 0 ? 'S' : 'N')} {Math.Abs(p.Longitude):0.000}°{(p.Longitude < 0 ? 'W' : 'E')} at {p.UtcTime:hh\\:mm\\:ss}");

    private string Frequencies(int station, uint mask)
    {
        var list = HfdlPduParser.Bits(mask).Select(i => Frequency(station, i)).ToList();
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    private string Frequency(int station, int index) =>
        stationFrequencyKhz?.Invoke(station, index) is { } khz ? khz.ToString("0.#", Inv) : $"#{index}";

    private string LpduSummaries(HfdlMpdu m) =>
        m.Lpdus.Count == 0 ? "no LPDUs" : string.Join(" | ", m.Lpdus.Select(Summary));

    private static string Printable(char c) => c < ' ' ? $"0x{(int)c:X2}" : c.ToString();

    private static string OneLine(string text, int max)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
