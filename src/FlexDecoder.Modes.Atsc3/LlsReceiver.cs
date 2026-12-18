using System.Globalization;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>An LLS table read from a PLP, and whether it differs from the last one of its kind.</summary>
public sealed record LlsReception(LlsTable Table, UdpDatagram Datagram, bool Changed);

/// <summary>
/// Stage 3 of the ATSC 3.0 chain: reads Low Level Signalling out of the Baseband Packets of a PLP
/// (A/322 §5.2) through ALP (A/330) and IPv4/UDP to 224.0.23.60:4937 (A/331 §6). Compressed IP
/// (ROHC-U) packets and TS packets are counted, not decoded; the Link Mapping Table is read, and
/// other datagrams are handed to <see cref="Datagram"/>.
/// <see cref="PlpReceiver"/> hands it the Baseband Packets of a PLP.
/// </summary>
public sealed class LlsReceiver
{
    private readonly AlpReader _alp = new();
    private readonly Dictionary<(int Id, int Group), int> _versions = [];

    public int AlpPackets { get; private set; }
    public int Ipv4Packets { get; private set; }
    public int CompressedIpPackets { get; private set; }
    public int SignalingPackets { get; private set; }
    public int TsPackets { get; private set; }
    public int BadIpPackets { get; private set; }
    public int LlsTables { get; private set; }
    public int DroppedAlpPackets => _alp.Dropped;

    /// <summary>Called with every UDP/IPv4 datagram read, LLS or not (for the SLS receiver).</summary>
    public Action<UdpDatagram>? Datagram { get; set; }

    /// <summary>The last Link Mapping Table read (A/330 §7.1.1), if any.</summary>
    public LinkMappingTable? LinkMapping { get; private set; }

    public void Reset()
    {
        _alp.Reset();
        _versions.Clear();
    }

    /// <summary>Baseband Packets were lost: drops any ALP packet in progress, keeps the table versions seen.</summary>
    public void Gap() => _alp.Reset();

    /// <summary>Reads one Baseband Packet and returns any LLS tables it completes.</summary>
    public List<LlsReception> Push(ReadOnlySpan<byte> basebandPacket)
    {
        var output = new List<LlsReception>();
        foreach (var packet in _alp.Push(basebandPacket))
            Handle(packet, output);
        return output;
    }

    /// <summary>Reads one whole ALP packet stream element, for streams already split into ALP packets.</summary>
    public List<LlsReception> PushAlp(ReadOnlySpan<byte> alpPacket)
    {
        var output = new List<LlsReception>();
        if (Alp.TryRead(alpPacket, out var packets, out _))
            foreach (var p in packets)
                Handle(p, output);
        return output;
    }

    private void Handle(AlpPacket packet, List<LlsReception> output)
    {
        AlpPackets++;
        switch (packet.Type)
        {
            case AlpPacketType.Ipv4:
                Ipv4Packets++;
                if (!UdpDatagram.TryParse(packet.Payload, out var datagram))
                {
                    BadIpPackets++;
                    return;
                }
                if (!datagram.IsLls)
                {
                    Datagram?.Invoke(datagram);
                    return;
                }
                if (!LlsTable.TryParse(datagram.Payload, out var table))
                    return;
                LlsTables++;
                var key = (table.TableId, table.GroupId);
                bool changed = !_versions.TryGetValue(key, out int version) || version != table.Version;
                _versions[key] = table.Version;
                output.Add(new LlsReception(table, datagram, changed));
                break;
            case AlpPacketType.CompressedIp:
                CompressedIpPackets++;
                break;
            case AlpPacketType.LinkLayerSignaling:
                SignalingPackets++;
                if (packet.SignalingType == LinkMappingTable.SignalingType && packet.SignalingFormat == 0 && packet.SignalingEncoding == 0
                    && LinkMappingTable.TryParse(packet.Payload, out var lmt))
                    LinkMapping = lmt;
                break;
            case AlpPacketType.MpegTs:
                TsPackets += packet.TsPacketCount;
                break;
        }
    }

    /// <summary>The message the channel list would show for an LLS table.</summary>
    public static DecodedMessage ToMessage(LlsTable table, DateTimeOffset time, double frequencyHz, string source)
    {
        var inv = CultureInfo.InvariantCulture;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("LLS table", $"{table.TableName} (0x{table.TableId:X2}), version {table.Version.ToString(inv)}"),
            new("LLS group", $"{table.GroupId.ToString(inv)} of {table.GroupCount.ToString(inv)}"),
        };
        string summary;
        var tables = table.TableId == LlsTable.SignedMultiTableId ? table.Inner : [table];
        var parts = new List<string>();
        foreach (var t in tables)
            parts.Add(Describe(t, fields, inv));
        if (table.TableId == LlsTable.SignedMultiTableId)
        {
            fields.Add(new("Signature", table.SignatureLength is int n
                ? $"{n.ToString(inv)} bytes of CMS signed data (A/360), not checked"
                : "missing"));
            summary = "ATSC 3.0 signed LLS: " + string.Join("; ", parts);
        }
        else
            summary = parts.Count > 0 ? parts[0] : "ATSC 3.0 LLS";
        if (table.Error is not null)
            fields.Add(new("Error", table.Error));

        var raw = table.Xml ?? string.Join("\n", table.Inner.Select(t => t.Xml).Where(x => x is not null));
        if (raw.Length > 8000)
            raw = raw[..8000] + "…";
        return new DecodedMessage(Atsc3DecoderMode.ModeId, time, frequencyHz, source, summary, fields, raw, null);
    }

    private static string Describe(LlsTable t, List<KeyValuePair<string, string>> fields, CultureInfo inv)
    {
        if (t.Error is not null && t.TableId != LlsTable.SignedMultiTableId)
            fields.Add(new($"{t.TableName} error", t.Error));

        if (t.Slt is { } slt)
        {
            var bsid = string.Join(' ', slt.Bsids.Select(b => b.ToString(inv)));
            fields.Add(new("Broadcast stream ID", bsid.Length > 0 ? bsid : "none"));
            fields.Add(new("Services", slt.Services.Count.ToString(inv)));
            foreach (var s in slt.Services)
                fields.Add(new($"Service {s.ChannelNumber ?? "id " + s.ServiceId.ToString(inv)}", ServiceText(s, inv)));
            var listed = slt.Services.Where(s => !s.Hidden).Select(s =>
                (s.ChannelNumber is { } c ? c + " " : "") + (s.ShortServiceName ?? s.CategoryName) + (s.Protected ? " (protected)" : ""));
            return $"ATSC 3.0 SLT, BSID {bsid}: " + string.Join(", ", listed);
        }

        if (t.SystemTime is { } st)
        {
            fields.Add(new("TAI − UTC", $"{st.CurrentUtcOffset.ToString(inv)} s"));
            if (st.UtcLocalOffset is { } o)
                fields.Add(new("Station time zone", "UTC" + (o < TimeSpan.Zero ? "−" : "+") + o.Duration().ToString(@"h\:mm", inv)));
            fields.Add(new("Daylight saving", st.DsStatus ? "in effect" : "not in effect"));
            if (st.DsDayOfMonth is int day)
                fields.Add(new("Daylight saving change", $"day {day.ToString(inv)}" + (st.DsHour is int h ? $", {h.ToString("00", inv)}:00 station time" : "")));
            if (st.Leap59 || st.Leap61)
                fields.Add(new("Leap second", st.Leap61 ? "61-second last minute today" : "59-second last minute today"));
            if (st.PtpPrepend != 0)
                fields.Add(new("PTP seconds, upper 16 bits", st.PtpPrepend.ToString(inv)));
            return "ATSC 3.0 system time: " + st;
        }

        if (t.Aeat is { } aeat)
        {
            if (aeat.AeaTableId is not null)
                fields.Add(new("AEAT id", aeat.AeaTableId));
            int i = 0;
            foreach (var m in aeat.Messages)
            {
                string p = aeat.Messages.Count > 1 ? $"AEA {++i} " : "AEA ";
                fields.Add(new(p + "id", m.AeaId));
                fields.Add(new(p + "type", m.AeaType + (m.RefAeaIds.Count > 0 ? " of " + string.Join(' ', m.RefAeaIds) : "")));
                fields.Add(new(p + "issuer", m.Issuer));
                fields.Add(new(p + "audience", m.Audience + (m.SubAudience.Count > 0 ? " (" + string.Join(", ", m.SubAudience) + ")" : "")));
                if (m.PriorityName is { } pr) fields.Add(new(p + "priority", pr));
                if (m.Category is { } cat) fields.Add(new(p + "category", cat));
                fields.Add(new(p + "wake-up", m.Wakeup ? "yes" : "no"));
                if (m.EventCode is { } code) fields.Add(new(p + "event code", $"{code.Tag} {code.Text}"));
                foreach (var d in m.EventDescriptions) fields.Add(new(p + $"event ({d.Tag})", d.Text));
                if (m.Effective is { } ef) fields.Add(new(p + "effective", ef.ToString("u", inv)));
                if (m.Expires is { } ex) fields.Add(new(p + "expires", ex.ToString("u", inv)));
                if (m.Locations.Count > 0)
                    fields.Add(new(p + "locations", string.Join(", ", m.Locations.Select(l => $"{l.Tag} {l.Text}"))));
                foreach (var text in m.Texts) fields.Add(new(p + $"text ({text.Tag})", text.Text));
                if (m.LiveMediaServiceId is int sid)
                    fields.Add(new(p + "live media", $"service {sid.ToString(inv)} on BSID {string.Join(' ', m.LiveMediaBsids)}"));
                if (m.MediaUrls.Count > 0) fields.Add(new(p + "media", string.Join(", ", m.MediaUrls)));
            }
            var first = aeat.Messages.FirstOrDefault();
            if (first is null)
                return "ATSC 3.0 AEAT: no messages";
            var what = first.EventDescriptions.FirstOrDefault()?.Text ?? first.EventCode?.Text ?? first.Category ?? "alert";
            return $"ATSC 3.0 EMERGENCY {first.AeaType.ToUpperInvariant()}: {what} from {first.Issuer}"
                + (aeat.Messages.Count > 1 ? $" (+{aeat.Messages.Count - 1} more)" : "");
        }

        return $"ATSC 3.0 LLS {t.TableName}";
    }

    private static string ServiceText(SltService s, CultureInfo inv)
    {
        var parts = new List<string>();
        if (s.ShortServiceName is { } name) parts.Add(name);
        parts.Add(s.CategoryName);
        parts.Add($"service id {s.ServiceId.ToString(inv)}");
        if (s.Protected)
            parts.Add("protected: one or more components are encrypted and are not decoded");
        if (s.Hidden) parts.Add("hidden");
        if (s.HideInGuide == true) parts.Add("not in guide");
        if (s.BroadbandAccessRequired == true) parts.Add("needs broadband");
        if (s.Essential == false) parts.Add("essential part elsewhere");
        if (s.SimulcastTsid is int tsid) parts.Add($"ATSC 1.0 simulcast TSID {tsid.ToString(inv)}");
        if (s.Signaling is { } sls) parts.Add("SLS " + sls);
        parts.Add($"seq {s.SltSvcSeqNum.ToString(inv)}");
        return string.Join(", ", parts);
    }
}
