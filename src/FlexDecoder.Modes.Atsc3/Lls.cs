using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// One Low Level Signalling table (ATSC A/331:2026-04 §6.2, Table 6.1): the first bytes of every
/// UDP datagram sent to 224.0.23.60:4937. The body of an SLT, SystemTime, AEAT or other XML
/// table is gzip-compressed XML; a SignedMultiTable holds several tables and a CMS signature,
/// which is passed over unchecked.
/// </summary>
public sealed record LlsTable(int TableId, int GroupId, int GroupCount, int Version)
{
    public const int SltId = 0x01, RrtId = 0x02, SystemTimeId = 0x03, AeatId = 0x04,
        OnscreenMessageId = 0x05, SignedMultiTableId = 0xFE, UserDefinedId = 0xFF;

    /// <summary>Largest XML document accepted after gunzip, against compression bombs.</summary>
    public const int MaxXmlBytes = 1 << 20;

    /// <summary>The table's XML after gunzip, when it is an XML table and could be inflated.</summary>
    public string? Xml { get; init; }

    public ServiceListTable? Slt { get; init; }
    public SystemTimeFragment? SystemTime { get; init; }
    public AdvancedEmergencyAlertTable? Aeat { get; init; }

    /// <summary>The tables inside a SignedMultiTable.</summary>
    public IReadOnlyList<LlsTable> Inner { get; init; } = [];

    /// <summary>A SignedMultiTable's signature length in bytes (A/360 CMS; not verified here).</summary>
    public int? SignatureLength { get; init; }

    /// <summary>Why the body could not be read, if it could not.</summary>
    public string? Error { get; init; }

    public string TableName => Name(TableId);

    public static string Name(int id) => id switch
    {
        SltId => "SLT",
        RrtId => "RRT",
        SystemTimeId => "SystemTime",
        AeatId => "AEAT",
        OnscreenMessageId => "OnscreenMessageNotification",
        SignedMultiTableId => "SignedMultiTable",
        UserDefinedId => "UserDefined",
        0 => "reserved (0x00)",
        _ => $"table 0x{id:X2}",
    };

    /// <summary>Reads an LLS table from a UDP payload; false when it is too short to hold one.</summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out LlsTable table)
    {
        table = null!;
        if (data.Length < 4)
            return false;
        var head = new LlsTable(data[0], data[1], data[2] + 1, data[3]);
        table = head.WithBody(data[4..]);
        return true;
    }

    private LlsTable WithBody(ReadOnlySpan<byte> body)
    {
        if (TableId == SignedMultiTableId)
            return ReadSignedMulti(body);
        if (TableId == 0 || TableId is > OnscreenMessageId and < SignedMultiTableId)
            return this;

        string xml;
        try
        {
            xml = Gunzip(body);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return this with { Error = "gzip: " + e.Message };
        }

        try
        {
            var root = ParseXml(xml).Root!;
            return TableId switch
            {
                SltId => this with { Xml = xml, Slt = ServiceListTable.FromXml(root) },
                SystemTimeId => this with { Xml = xml, SystemTime = SystemTimeFragment.FromXml(root) },
                AeatId => this with { Xml = xml, Aeat = AdvancedEmergencyAlertTable.FromXml(root) },
                _ => this with { Xml = xml },
            };
        }
        catch (Exception e) when (e is XmlException or FormatException or OverflowException)
        {
            return this with { Xml = xml, Error = "XML: " + e.Message };
        }
    }

    private LlsTable ReadSignedMulti(ReadOnlySpan<byte> body)
    {
        // A/331 Table 6.17.
        if (body.Length < 1)
            return this with { Error = "SignedMultiTable is empty" };
        int count = body[0];
        int offset = 1;
        var inner = new List<LlsTable>();
        for (int i = 0; i < count; i++)
        {
            if (offset + 4 > body.Length)
                return this with { Inner = inner, Error = "SignedMultiTable is cut short" };
            int id = body[offset], version = body[offset + 1];
            int length = (body[offset + 2] << 8) | body[offset + 3];
            offset += 4;
            if (offset + length > body.Length)
                return this with { Inner = inner, Error = "SignedMultiTable is cut short" };
            if (id is not (0 or SignedMultiTableId))
                inner.Add(new LlsTable(id, GroupId, GroupCount, version).WithBody(body.Slice(offset, length)));
            offset += length;
        }
        int? signature = offset + 2 <= body.Length ? (body[offset] << 8) | body[offset + 1] : null;
        return this with { Inner = inner, SignatureLength = signature };
    }

    internal static string Gunzip(ReadOnlySpan<byte> body)
    {
        using var input = new MemoryStream(body.ToArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int n;
        while ((n = gzip.Read(buffer)) > 0)
        {
            output.Write(buffer, 0, n);
            if (output.Length > MaxXmlBytes)
                throw new InvalidDataException("inflates past " + MaxXmlBytes + " bytes");
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    internal static XDocument ParseXml(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes,
        };
        using var reader = XmlReader.Create(new StringReader(xml.TrimStart('﻿')), settings);
        return XDocument.Load(reader);
    }

    /// <summary>An LLS table with a gzip'd XML body, ready for a UDP datagram.</summary>
    public static byte[] Build(int tableId, int groupId, int groupCount, int version, string xml)
    {
        using var output = new MemoryStream();
        output.Write([(byte)tableId, (byte)groupId, (byte)(groupCount - 1), (byte)version]);
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(xml));
        return output.ToArray();
    }

    /// <summary>A SignedMultiTable around already-built tables (each id, version, body), with a dummy signature.</summary>
    public static byte[] BuildSignedMulti(int groupId, int groupCount, int version,
        IReadOnlyList<(int Id, int Version, byte[] Body)> tables, int signatureLength = 0)
    {
        var bytes = new List<byte> { SignedMultiTableId, (byte)groupId, (byte)(groupCount - 1), (byte)version, (byte)tables.Count };
        foreach (var (id, v, body) in tables)
        {
            bytes.AddRange([(byte)id, (byte)v, (byte)(body.Length >> 8), (byte)body.Length]);
            bytes.AddRange(body);
        }
        bytes.AddRange([(byte)(signatureLength >> 8), (byte)signatureLength]);
        bytes.AddRange(new byte[signatureLength]);
        return [.. bytes];
    }

    /// <summary>The gzip'd XML body alone, for <see cref="BuildSignedMulti"/>.</summary>
    public static byte[] GzipBody(string xml) => Build(0, 0, 1, 0, xml)[4..];
}

/// <summary>Attribute reading shared by the LLS fragments: namespaces are ignored, by local name.</summary>
internal static class XmlRead
{
    public static IEnumerable<XElement> Children(this XElement e, string name) =>
        e.Elements().Where(c => c.Name.LocalName == name);

    public static XElement? Child(this XElement e, string name) => e.Children(name).FirstOrDefault();

    public static string? Attr(this XElement e, string name) =>
        e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    public static int? Int(this XElement e, string name) =>
        e.Attr(name) is { } s ? int.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture) : null;

    public static bool Bool(this XElement e, string name, bool fallback = false) =>
        e.Attr(name) is { } s ? XmlConvert.ToBoolean(s.Trim()) : fallback;

    public static bool? OptionalBool(this XElement e, string name) =>
        e.Attr(name) is { } s ? XmlConvert.ToBoolean(s.Trim()) : null;

    public static DateTimeOffset? Time(this XElement e, string name) =>
        e.Attr(name) is { } s ? XmlConvert.ToDateTimeOffset(s.Trim()) : null;

    public static IReadOnlyList<int> IntList(string? s) =>
        s is null ? [] : s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(v => int.Parse(v, NumberStyles.Integer, CultureInfo.InvariantCulture)).ToList();
}

/// <summary>The Service List Table (A/331 §6.3, Table 6.2).</summary>
public sealed record ServiceListTable(IReadOnlyList<int> Bsids, IReadOnlyList<SltService> Services)
{
    public const string Namespace = "tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/SLT/1.0/";

    public static ServiceListTable FromXml(XElement root)
    {
        if (root.Name.LocalName != "SLT")
            throw new FormatException($"root element is {root.Name.LocalName}, not SLT");
        return new ServiceListTable(XmlRead.IntList(root.Attr("bsid")),
            root.Children("Service").Select(SltService.FromXml).ToList());
    }

    public string ToXml()
    {
        XNamespace ns = Namespace;
        var root = new XElement(ns + "SLT", new XAttribute("bsid", string.Join(' ', Bsids)),
            Services.Select(s => s.ToXml(ns)));
        return root.ToString(SaveOptions.DisableFormatting);
    }
}

/// <summary>One SLT.Service (A/331 §6.3). Only what a receiver lists and tunes by; nothing protected is opened.</summary>
public sealed record SltService(int ServiceId, int SltSvcSeqNum, int ServiceCategory)
{
    public string? GlobalServiceId { get; init; }
    public bool Protected { get; init; }
    public int? MajorChannelNo { get; init; }
    public int? MinorChannelNo { get; init; }
    public string? ShortServiceName { get; init; }
    public bool Hidden { get; init; }
    public bool? HideInGuide { get; init; }
    public bool? BroadbandAccessRequired { get; init; }
    public bool? Essential { get; init; }
    public string? DrmSystemId { get; init; }
    public int? SimulcastTsid { get; init; }
    public SlsBootstrap? Signaling { get; init; }

    /// <summary>"7.1"-style virtual channel number, when both halves are given.</summary>
    public string? ChannelNumber => MajorChannelNo is int a && MinorChannelNo is int b ? $"{a}.{b}" : null;

    public string CategoryName => Category(ServiceCategory);

    /// <summary>A/331 Table 6.4.</summary>
    public static string Category(int value) => value switch
    {
        1 => "Linear A/V",
        2 => "Linear audio only",
        3 => "App-based",
        4 => "ESG",
        5 => "deprecated (5)",
        6 => "DRM data",
        7 => "Data",
        8 => "Common data",
        0 => "reserved (0)",
        _ => $"industry reserved ({value})",
    };

    public static SltService FromXml(XElement e)
    {
        var sls = e.Child("BroadcastSvcSignaling");
        return new SltService(e.Int("serviceId") ?? throw new FormatException("Service without serviceId"),
            e.Int("sltSvcSeqNum") ?? 0, e.Int("serviceCategory") ?? 0)
        {
            GlobalServiceId = e.Attr("globalServiceID"),
            Protected = e.Bool("protected"),
            MajorChannelNo = e.Int("majorChannelNo"),
            MinorChannelNo = e.Int("minorChannelNo"),
            ShortServiceName = e.Attr("shortServiceName"),
            Hidden = e.Bool("hidden"),
            HideInGuide = e.OptionalBool("hideInGuide"),
            BroadbandAccessRequired = e.OptionalBool("broadbandAccessRequired"),
            Essential = e.OptionalBool("essential"),
            DrmSystemId = e.Attr("drmSystemID"),
            SimulcastTsid = e.Child("SimulcastTSID") is { } tsid
                ? int.Parse(tsid.Value.Trim(), CultureInfo.InvariantCulture) : null,
            Signaling = sls is null ? null : new SlsBootstrap(
                sls.Int("slsProtocol") ?? 0, sls.Int("slsMajorProtocolVersion") ?? 1,
                sls.Int("slsMinorProtocolVersion") ?? 0, sls.Attr("slsDestinationIpAddress") ?? "",
                sls.Int("slsDestinationUdpPort") ?? 0, sls.Attr("slsSourceIpAddress")),
        };
    }

    public XElement ToXml(XNamespace ns)
    {
        var e = new XElement(ns + "Service",
            new XAttribute("serviceId", ServiceId),
            new XAttribute("sltSvcSeqNum", SltSvcSeqNum),
            new XAttribute("serviceCategory", ServiceCategory));
        void Add(string name, object? value)
        {
            if (value is not null)
                e.Add(new XAttribute(name, value is bool b ? (b ? "true" : "false") : value));
        }
        Add("globalServiceID", GlobalServiceId);
        Add("protected", Protected ? true : null);
        Add("majorChannelNo", MajorChannelNo);
        Add("minorChannelNo", MinorChannelNo);
        Add("shortServiceName", ShortServiceName);
        Add("hidden", Hidden ? true : null);
        Add("hideInGuide", HideInGuide);
        Add("broadbandAccessRequired", BroadbandAccessRequired);
        Add("essential", Essential);
        Add("drmSystemID", DrmSystemId);
        if (SimulcastTsid is int tsid)
            e.Add(new XElement(ns + "SimulcastTSID", tsid));
        if (Signaling is { } s)
        {
            var sls = new XElement(ns + "BroadcastSvcSignaling",
                new XAttribute("slsProtocol", s.Protocol),
                new XAttribute("slsMajorProtocolVersion", s.MajorVersion),
                new XAttribute("slsMinorProtocolVersion", s.MinorVersion),
                new XAttribute("slsDestinationIpAddress", s.DestinationIpAddress),
                new XAttribute("slsDestinationUdpPort", s.DestinationUdpPort));
            if (s.SourceIpAddress is not null)
                sls.Add(new XAttribute("slsSourceIpAddress", s.SourceIpAddress));
            e.Add(sls);
        }
        return e;
    }
}

/// <summary>SLT.Service.BroadcastSvcSignaling: where the Service Layer Signalling is sent.</summary>
public sealed record SlsBootstrap(int Protocol, int MajorVersion, int MinorVersion,
    string DestinationIpAddress, int DestinationUdpPort, string? SourceIpAddress)
{
    /// <summary>A/331 Table 6.6.</summary>
    public string ProtocolName => Protocol switch { 1 => "ROUTE", 2 => "MMTP", _ => $"reserved ({Protocol})" };

    public override string ToString() =>
        $"{ProtocolName} {MajorVersion}.{MinorVersion} {(SourceIpAddress is null ? "" : SourceIpAddress + " → ")}{DestinationIpAddress}:{DestinationUdpPort}";
}

/// <summary>The SystemTime fragment (A/331 §6.4, Table 6.8).</summary>
public sealed record SystemTimeFragment(int CurrentUtcOffset)
{
    public const string Namespace = "tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/SYSTIME/1.0/";

    public int PtpPrepend { get; init; }
    public bool Leap59 { get; init; }
    public bool Leap61 { get; init; }
    public TimeSpan? UtcLocalOffset { get; init; }
    public bool DsStatus { get; init; }
    public int? DsDayOfMonth { get; init; }
    public int? DsHour { get; init; }

    public static SystemTimeFragment FromXml(XElement root)
    {
        if (root.Name.LocalName != "SystemTime")
            throw new FormatException($"root element is {root.Name.LocalName}, not SystemTime");
        return new SystemTimeFragment(root.Int("currentUtcOffset") ?? throw new FormatException("no currentUtcOffset"))
        {
            PtpPrepend = root.Int("ptpPrepend") ?? 0,
            Leap59 = root.Bool("leap59"),
            Leap61 = root.Bool("leap61"),
            UtcLocalOffset = root.Attr("utcLocalOffset") is { } d ? XmlConvert.ToTimeSpan(d.Trim()) : null,
            DsStatus = root.Bool("dsStatus"),
            DsDayOfMonth = root.Int("dsDayOfMonth"),
            DsHour = root.Int("dsHour"),
        };
    }

    public string ToXml()
    {
        XNamespace ns = Namespace;
        var e = new XElement(ns + "SystemTime", new XAttribute("currentUtcOffset", CurrentUtcOffset));
        if (PtpPrepend != 0) e.Add(new XAttribute("ptpPrepend", PtpPrepend));
        if (Leap59) e.Add(new XAttribute("leap59", "true"));
        if (Leap61) e.Add(new XAttribute("leap61", "true"));
        if (UtcLocalOffset is { } o) e.Add(new XAttribute("utcLocalOffset", XmlConvert.ToString(o)));
        if (DsStatus) e.Add(new XAttribute("dsStatus", "true"));
        if (DsDayOfMonth is int day) e.Add(new XAttribute("dsDayOfMonth", day));
        if (DsHour is int hour) e.Add(new XAttribute("dsHour", hour));
        return e.ToString(SaveOptions.DisableFormatting);
    }

    public override string ToString()
    {
        var parts = new List<string> { $"TAI−UTC {CurrentUtcOffset} s" };
        if (UtcLocalOffset is { } o)
            parts.Add("station UTC" + (o < TimeSpan.Zero ? "−" : "+") + o.Duration().ToString(@"h\:mm", CultureInfo.InvariantCulture));
        parts.Add(DsStatus ? "daylight saving on" : "daylight saving off");
        if (DsDayOfMonth is int day)
            parts.Add($"change on day {day}" + (DsHour is int h ? $" at {h:00}:00" : ""));
        if (Leap59) parts.Add("59-second minute tonight");
        if (Leap61) parts.Add("61-second minute tonight");
        if (PtpPrepend != 0) parts.Add($"PTP prepend {PtpPrepend}");
        return string.Join(", ", parts);
    }
}

/// <summary>The Advanced Emergency Alert Table (A/331 §6.5, Table 6.10).</summary>
public sealed record AdvancedEmergencyAlertTable(string? AeaTableId, IReadOnlyList<AeaMessage> Messages)
{
    public const string Namespace = "tag:atsc.org,2016:XMLSchemas/ATSC3/Delivery/AEAT/1.0/";

    public static AdvancedEmergencyAlertTable FromXml(XElement root)
    {
        if (root.Name.LocalName != "AEAT")
            throw new FormatException($"root element is {root.Name.LocalName}, not AEAT");
        return new AdvancedEmergencyAlertTable(root.Attr("aeaTableId"),
            root.Children("AEA").Select(AeaMessage.FromXml).ToList());
    }

    public string ToXml()
    {
        XNamespace ns = Namespace;
        var root = new XElement(ns + "AEAT", Messages.Select(m => m.ToXml(ns)));
        if (AeaTableId is not null)
            root.Add(new XAttribute("aeaTableId", AeaTableId));
        return root.ToString(SaveOptions.DisableFormatting);
    }
}

/// <summary>A language-tagged string (EventDesc, AEAText, ServiceName) or a typed code (EventCode, Location).</summary>
public sealed record TaggedText(string Tag, string Text);

/// <summary>One AEA message (A/331 §6.5).</summary>
public sealed record AeaMessage(string AeaId, string Issuer, string Audience, string AeaType)
{
    public IReadOnlyList<string> SubAudience { get; init; } = [];
    public IReadOnlyList<string> RefAeaIds { get; init; } = [];
    public int? Priority { get; init; }
    public string? Category { get; init; }
    public bool Wakeup { get; init; }
    public DateTimeOffset? Effective { get; init; }
    public DateTimeOffset? Expires { get; init; }
    public TaggedText? EventCode { get; init; }
    public IReadOnlyList<TaggedText> EventDescriptions { get; init; } = [];
    public IReadOnlyList<TaggedText> Locations { get; init; } = [];
    public IReadOnlyList<TaggedText> Texts { get; init; } = [];
    public IReadOnlyList<int> LiveMediaBsids { get; init; } = [];
    public int? LiveMediaServiceId { get; init; }
    public IReadOnlyList<string> MediaUrls { get; init; } = [];

    /// <summary>A/331 Table 6.13.</summary>
    public string? PriorityName => Priority switch
    {
        null => null,
        4 => "4 maximum",
        3 => "3 high",
        2 => "2 moderate",
        1 => "1 low",
        0 => "0 minor",
        _ => $"{Priority} reserved",
    };

    public static AeaMessage FromXml(XElement e)
    {
        var header = e.Child("Header");
        var live = e.Child("LiveMedia");
        static TaggedText Tagged(XElement x, string attr) => new(x.Attr(attr) ?? "", x.Value.Trim());
        return new AeaMessage(e.Attr("aeaId") ?? "", e.Attr("issuer") ?? "", e.Attr("audience") ?? "", e.Attr("aeaType") ?? "")
        {
            SubAudience = (e.Attr("subAudience") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
            RefAeaIds = (e.Attr("refAEAId") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
            Priority = e.Int("priority"),
            Category = e.Attr("category"),
            Wakeup = e.Bool("wakeup"),
            Effective = header?.Time("effective"),
            Expires = header?.Time("expires"),
            EventCode = header?.Child("EventCode") is { } code ? Tagged(code, "type") : null,
            EventDescriptions = header?.Children("EventDesc").Select(x => Tagged(x, "lang")).ToList() ?? [],
            Locations = header?.Children("Location").Select(x => Tagged(x, "type")).ToList() ?? [],
            Texts = e.Children("AEAText").Select(x => Tagged(x, "lang")).ToList(),
            LiveMediaBsids = XmlRead.IntList(live?.Attr("bsid")),
            LiveMediaServiceId = live?.Int("serviceId"),
            MediaUrls = e.Children("Media").Select(m => m.Attr("url") ?? "").ToList(),
        };
    }

    public XElement ToXml(XNamespace ns)
    {
        var e = new XElement(ns + "AEA",
            new XAttribute("aeaId", AeaId), new XAttribute("issuer", Issuer),
            new XAttribute("audience", Audience), new XAttribute("aeaType", AeaType));
        if (SubAudience.Count > 0) e.Add(new XAttribute("subAudience", string.Join(' ', SubAudience)));
        if (RefAeaIds.Count > 0) e.Add(new XAttribute("refAEAId", string.Join(' ', RefAeaIds)));
        if (Priority is int p) e.Add(new XAttribute("priority", p));
        if (Category is not null) e.Add(new XAttribute("category", Category));
        if (Wakeup) e.Add(new XAttribute("wakeup", "true"));
        if (Effective is not null || Expires is not null || EventCode is not null || EventDescriptions.Count > 0 || Locations.Count > 0)
        {
            var h = new XElement(ns + "Header");
            if (Effective is { } ef) h.Add(new XAttribute("effective", XmlConvert.ToString(ef)));
            if (Expires is { } ex) h.Add(new XAttribute("expires", XmlConvert.ToString(ex)));
            if (EventCode is { } c) h.Add(new XElement(ns + "EventCode", new XAttribute("type", c.Tag), c.Text));
            foreach (var d in EventDescriptions) h.Add(new XElement(ns + "EventDesc", new XAttribute("lang", d.Tag), d.Text));
            foreach (var l in Locations) h.Add(new XElement(ns + "Location", new XAttribute("type", l.Tag), l.Text));
            e.Add(h);
        }
        foreach (var t in Texts)
            e.Add(new XElement(ns + "AEAText", new XAttribute("lang", t.Tag), t.Text));
        if (LiveMediaServiceId is int sid)
            e.Add(new XElement(ns + "LiveMedia", new XAttribute("bsid", string.Join(' ', LiveMediaBsids)), new XAttribute("serviceId", sid)));
        foreach (var url in MediaUrls)
            e.Add(new XElement(ns + "Media", new XAttribute("url", url)));
        return e;
    }
}
