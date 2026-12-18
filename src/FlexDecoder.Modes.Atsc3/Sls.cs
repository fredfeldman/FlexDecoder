using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Atsc3;

/// <summary>
/// USBD (A/331 §7.1.3, Table 7.3 for ROUTE; §7.2.1, Table 7.8 for MMTP): the Service's names and
/// delivery paths, and for MMTP its MMT package and components.
/// </summary>
public sealed record UsbdInfo(int ServiceId, bool Active, IReadOnlyList<(string Lang, string Name)> Names,
    IReadOnlyList<string> BroadcastPatterns, IReadOnlyList<string> UnicastPatterns,
    string? MmtPackageId = null, IReadOnlyList<UsbdComponent>? Components = null);

/// <summary>A ComponentInfo of the MMTP USBD (A/331 §7.2.1.1): its id is the MP table's asset_id.</summary>
public sealed record UsbdComponent(int Type, int Role, bool Protected, string Id, string? Name)
{
    public string Kind => Type switch { 0 => "audio", 1 => "video", 2 => "captions", _ => $"component type {Type}" };

    public string RoleName => (Type, Role) switch
    {
        (_, 255) => "unknown role",
        (0, 0) => "complete main",
        (0, 1) => "music and effects",
        (0, 2) => "dialog",
        (0, 3) => "commentary",
        (0, 4) => "visually impaired",
        (0, 5) => "hearing impaired",
        (0, 6) => "voice-over",
        (1, 0) => "primary video",
        (2, 0) => "normal",
        (2, 1) => "easy reader",
        _ => $"role {Role}",
    };
}

/// <summary>An LCT channel of a ROUTE session (A/331 Table 7.4, Table A.3.1).</summary>
public sealed record LctChannelInfo(long Tsi, long? BandwidthKbps, bool? RealTime, string? RepId, string? ContentType,
    string? Lang, IReadOnlyList<int> Codepoints, bool Repair, int Files);

/// <summary>A ROUTE session of the S-TSID; null addresses default to the SLS session's.</summary>
public sealed record RouteSessionInfo(string? Source, string? Destination, int? Port, IReadOnlyList<LctChannelInfo> Channels);

/// <summary>A DASH Representation (as far as identification goes).</summary>
public sealed record RepresentationInfo(string? Id, long? Bandwidth, int? Width, int? Height, string? FrameRate, string? Codecs, string? SamplingRate);

/// <summary>A DASH AdaptationSet: one component of the Service.</summary>
public sealed record AdaptationInfo(string? ContentType, string? MimeType, string? Lang, string? Codecs,
    IReadOnlyList<string> Roles, IReadOnlyList<string> Protection, IReadOnlyList<RepresentationInfo> Representations)
{
    /// <summary>video, audio, text or the media type's top level.</summary>
    public string Kind => ContentType ?? MimeType?.Split('/')[0] ?? Representations.FirstOrDefault()?.Codecs ?? "component";

    public bool Protected => Protection.Count > 0;
}

/// <summary>The parts of a DASH MPD (A/331 §7.1.5) that say what a Service carries.</summary>
public sealed record MpdInfo(string? Type, DateTimeOffset? AvailabilityStart, IReadOnlyList<AdaptationInfo> Components);

/// <summary>One Broadcaster Application in the HELD (A/331 §7.1.8, Table 7.6).</summary>
public sealed record HeldApp(string? AppContextId, string? EntryPackageUrl, string? EntryPageUrl, string? BroadbandEntryPageUrl,
    string? RequiredCapabilities, DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil);

/// <summary>What one SLS package said, fragment by fragment.</summary>
public sealed record ServiceSignaling(UsbdInfo? Usbd, IReadOnlyList<RouteSessionInfo>? Sessions, MpdInfo? Mpd,
    IReadOnlyList<HeldApp>? Apps, IReadOnlyList<string> Others, IReadOnlyList<string> Errors)
{
    /// <summary>Any component the MPD marks with ContentProtection, or the MMTP USBD marks protected.</summary>
    public bool Protected => Mpd?.Components.Any(c => c.Protected) == true || Usbd?.Components?.Any(c => c.Protected) == true;

    public static ServiceSignaling Read(SlsPackage package) =>
        Read(package.Fragments, package.Error is null ? [] : [package.Error]);

    /// <summary>Reads SLS fragments, however they were delivered.</summary>
    public static ServiceSignaling Read(IEnumerable<SlsFragment> fragments, IEnumerable<string> problems)
    {
        UsbdInfo? usbd = null;
        List<RouteSessionInfo>? sessions = null;
        MpdInfo? mpd = null;
        List<HeldApp>? apps = null;
        var others = new List<string>();
        var errors = new List<string>(problems);
        foreach (var f in fragments)
        {
            XElement root;
            try
            {
                root = LlsTable.ParseXml(f.Text).Root!;
            }
            catch (XmlException e)
            {
                errors.Add($"{f.ContentType}: {e.Message}");
                continue;
            }
            try
            {
                switch (root.Name.LocalName)
                {
                    case "BundleDescriptionROUTE":
                    case "BundleDescriptionMMT":
                        usbd = ReadUsbd(root);
                        break;
                    case "S-TSID":
                        sessions = ReadStsid(root);
                        break;
                    case "MPD":
                        mpd = ReadMpd(root);
                        break;
                    case "HELD":
                        apps = ReadHeld(root);
                        break;
                    case "AssociatedProcedureDescription":
                        others.Add("APD");
                        break;
                    case "DWD":
                        others.Add($"DWD ({root.Elements().Count().ToString(CultureInfo.InvariantCulture)} entries)");
                        break;
                    default:
                        others.Add(root.Name.LocalName);
                        break;
                }
            }
            catch (Exception e) when (e is FormatException or OverflowException)
            {
                errors.Add($"{root.Name.LocalName}: {e.Message}");
            }
        }
        return new ServiceSignaling(usbd, sessions, mpd, apps, others, errors);
    }

    private static UsbdInfo ReadUsbd(XElement root)
    {
        var usd = root.Child("UserServiceDescription") ?? throw new FormatException("no UserServiceDescription");
        var names = usd.Children("Name").Select(n => (n.Attr("lang") ?? "", n.Value.Trim())).ToList();
        var broadcast = new List<string>();
        var unicast = new List<string>();
        foreach (var dm in usd.Children("DeliveryMethod"))
        {
            foreach (var b in dm.Children("BroadcastAppService"))
                broadcast.AddRange(b.Children("BasePattern").Select(p => p.Value.Trim()));
            foreach (var u in dm.Children("UnicastAppService"))
                unicast.AddRange(u.Children("BasePattern").Select(p => p.Value.Trim()));
        }
        var components = usd.Children("ComponentInfo").Select(c => new UsbdComponent(c.Int("componentType") ?? -1, c.Int("componentRole") ?? 255,
            c.Bool("componentProtectedFlag"), c.Attr("componentId") ?? "", c.Attr("componentName"))).ToList();
        return new UsbdInfo(usd.Int("serviceId") ?? -1, usd.Bool("serviceStatus", true), names, broadcast, unicast,
            usd.Child("MPUComponent")?.Attr("mmtPackageId"), components.Count > 0 ? components : null);
    }

    private static List<RouteSessionInfo> ReadStsid(XElement root)
    {
        var sessions = new List<RouteSessionInfo>();
        foreach (var rs in root.Children("RS"))
        {
            var channels = new List<LctChannelInfo>();
            foreach (var ls in rs.Children("LS"))
            {
                var src = ls.Child("SrcFlow");
                var media = src?.Child("ContentInfo")?.Child("MediaInfo");
                var codepoints = src?.Children("Payload").Select(p => p.Int("codePoint") ?? 0).ToList() ?? [];
                int files = src?.Child("EFDT")?.Child("FDT-Instance")?.Children("File").Count() ?? 0;
                channels.Add(new LctChannelInfo(
                    long.Parse(ls.Attr("tsi") ?? throw new FormatException("LS with no tsi"), CultureInfo.InvariantCulture),
                    ls.Attr("bw") is { } bw ? long.Parse(bw, CultureInfo.InvariantCulture) : null,
                    src?.OptionalBool("rt"), media?.Attr("repId"), media?.Attr("contentType"), media?.Attr("lang"),
                    codepoints, ls.Child("RepairFlow") is not null, files));
            }
            sessions.Add(new RouteSessionInfo(rs.Attr("sIpAddr"), rs.Attr("dIpAddr"), rs.Int("dPort"), channels));
        }
        return sessions;
    }

    private static MpdInfo ReadMpd(XElement root)
    {
        var components = new List<AdaptationInfo>();
        foreach (var period in root.Children("Period"))
        {
            foreach (var set in period.Children("AdaptationSet"))
            {
                var reps = set.Children("Representation").Select(r => new RepresentationInfo(
                    r.Attr("id"), r.Attr("bandwidth") is { } b ? long.Parse(b, CultureInfo.InvariantCulture) : null,
                    r.Int("width") ?? set.Int("width"), r.Int("height") ?? set.Int("height"),
                    r.Attr("frameRate") ?? set.Attr("frameRate"), r.Attr("codecs") ?? set.Attr("codecs"),
                    r.Attr("audioSamplingRate") ?? set.Attr("audioSamplingRate"))).ToList();
                var protection = set.Children("ContentProtection").Concat(set.Children("Representation").SelectMany(r => r.Children("ContentProtection")))
                    .Select(p => p.Attr("schemeIdUri") ?? "unnamed scheme").Distinct().ToList();
                var roles = set.Children("Role").Select(r => r.Attr("value") ?? "").Where(v => v.Length > 0).ToList();
                components.Add(new AdaptationInfo(set.Attr("contentType"), set.Attr("mimeType") ?? set.Children("Representation").Select(r => r.Attr("mimeType")).FirstOrDefault(m => m is not null),
                    set.Attr("lang"), set.Attr("codecs"), roles, protection, reps));
            }
            break; // the first Period is the one on air
        }
        return new MpdInfo(root.Attr("type"), root.Time("availabilityStartTime"), components);
    }

    private static List<HeldApp> ReadHeld(XElement root) =>
        root.Children("HTMLEntryPackage").Select(p => new HeldApp(p.Attr("appContextId"), p.Attr("bcastEntryPackageUrl"),
            p.Attr("bcastEntryPageUrl"), p.Attr("bbandEntryPageUrl"), p.Attr("requiredCapabilities"),
            p.Time("validFrom"), p.Time("validUntil"))).ToList();
}

/// <summary>One SLS package read for a Service, and whether it differs from the last one.</summary>
public sealed record SlsReception(SltService Service, SlsBootstrap Session, SlsPackage Package, ServiceSignaling Signaling, bool Changed);

/// <summary>
/// Stage 4 of the ATSC 3.0 chain: Service Layer Signalling of the Services the SLT lists as
/// delivered by ROUTE (A/331 §7.1). Datagrams to a Service's SLS session are read as ROUTE packets
/// on TSI 0, delivery objects put back together, and each SLS package (TOI ≠ 0; TOI 0 is the
/// Extended FDT) opened and its fragments read. Only signalling is read: media are never touched,
/// and protected (A3SA/DRM) content is reported as protected, never decrypted. Services whose SLS
/// is sent over MMTP are read by <see cref="MmtSlsReceiver"/>.
/// </summary>
public sealed class SlsReceiver
{
    private readonly Dictionary<(string Destination, int Port), List<SltService>> _sessions = [];
    private readonly RouteObjectAssembler _objects = new();
    private readonly Dictionary<int, long> _toi = [];

    public int RoutePackets { get; private set; }
    public int BadRoutePackets { get; private set; }
    public int Objects { get; private set; }
    public int Packages { get; private set; }

    /// <summary>The ROUTE SLS sessions of the last SLT, destination address and port.</summary>
    public IEnumerable<(string Destination, int Port)> Sessions => _sessions.Keys;

    /// <summary>Services of the last SLT whose SLS goes over MMTP (read by <see cref="MmtSlsReceiver"/>).</summary>
    public IReadOnlyList<SltService> MmtpServices { get; private set; } = [];

    public void Reset()
    {
        _objects.Reset();
        _toi.Clear();
    }

    /// <summary>Takes the Services of a new SLT.</summary>
    public void Services(ServiceListTable slt)
    {
        _sessions.Clear();
        foreach (var s in slt.Services)
        {
            if (s.Signaling is not { Protocol: 1 } sls)
                continue;
            var key = (sls.DestinationIpAddress, sls.DestinationUdpPort);
            if (!_sessions.TryGetValue(key, out var list))
                _sessions[key] = list = [];
            list.Add(s);
        }
        MmtpServices = slt.Services.Where(s => s.Signaling is { Protocol: 2 }).ToList();
    }

    /// <summary>Takes a datagram from any PLP; returns the SLS packages it completes.</summary>
    public List<SlsReception> Push(UdpDatagram datagram)
    {
        var output = new List<SlsReception>();
        var key = (datagram.Destination.ToString(), datagram.DestinationPort);
        if (!_sessions.TryGetValue(key, out var services))
            return output;
        var service = services.FirstOrDefault(s => s.Signaling!.SourceIpAddress is null || s.Signaling.SourceIpAddress == datagram.Source.ToString());
        if (service is null)
            return output;
        if (!LctPacket.TryParse(datagram.Payload, out var packet))
        {
            BadRoutePackets++;
            return output;
        }
        RoutePackets++;
        if (packet.Tsi != 0 || packet.Toi == 0)
            return output; // SLS is on TSI 0; TOI 0 carries the Extended FDT
        var obj = _objects.Push($"{key.Item1}:{key.Item2}", packet);
        if (obj is null)
            return output;
        Objects++;
        var package = SlsPackage.Parse(packet.Toi, obj);
        Packages++;
        bool changed = !_toi.TryGetValue(service.ServiceId, out long last) || last != packet.Toi;
        _toi[service.ServiceId] = packet.Toi;
        output.Add(new SlsReception(service, service.Signaling!, package, ServiceSignaling.Read(package), changed));
        return output;
    }

    /// <summary>The message the channel list would show for an SLS package.</summary>
    public static DecodedMessage ToMessage(SlsReception r, DateTimeOffset time, double frequencyHz, string source)
    {
        var inv = CultureInfo.InvariantCulture;
        var s = r.Service;
        var sig = r.Signaling;
        string name = sig.Usbd?.Names.FirstOrDefault().Name is { Length: > 0 } n ? n : s.ShortServiceName ?? s.CategoryName;
        string channel = (s.ChannelNumber is { } c ? c + " " : "") + name;
        var fields = new List<KeyValuePair<string, string>>
        {
            new("Service", $"{channel}, service id {s.ServiceId.ToString(inv)}, {s.CategoryName}"),
            new("SLS session", r.Session.ToString()),
            new("SLS package", $"TOI 0x{r.Package.Toi:X8}: {r.Package.Contents}, version {r.Package.Version.ToString(inv)}"
                + (r.Package.Gzip ? ", gzip" : "") + (r.Package.Signed ? ", signed (signature not checked)" : "")),
        };

        bool isProtected = s.Protected || sig.Protected;
        if (isProtected)
            fields.Add(new("Protection", "protected (A3SA/DRM): its encrypted components are listed, never decrypted"));

        var parts = new List<string>();
        AddSignaling(fields, parts, sig, inv, s.ServiceId);

        string summary = $"ATSC 3.0 SLS, {channel}: " + (parts.Count > 0 ? string.Join("; ", parts) : r.Package.Contents)
            + (isProtected ? " (protected)" : "");
        var raw = string.Join("\n", r.Package.Fragments.Select(f => f.Text));
        if (raw.Length > 8000)
            raw = raw[..8000] + "…";
        return new DecodedMessage(Atsc3DecoderMode.ModeId, time, frequencyHz, source, summary, fields, raw, null);
    }

    /// <summary>The fields for what the USBD, MPD, S-TSID and HELD say, and the summary's parts.</summary>
    internal static void AddSignaling(List<KeyValuePair<string, string>> fields, List<string> parts, ServiceSignaling sig, CultureInfo inv, int serviceId)
    {
        if (sig.Usbd is { } u)
        {
            if (u.ServiceId != serviceId)
                fields.Add(new("USBD service id", $"{u.ServiceId.ToString(inv)} (the SLT says {serviceId.ToString(inv)})"));
            foreach (var (lang, text) in u.Names)
                fields.Add(new(lang.Length > 0 ? $"Name ({lang})" : "Name", text));
            if (!u.Active)
                fields.Add(new("Status", "inactive"));
            if (u.BroadcastPatterns.Count > 0)
                fields.Add(new("Broadcast", string.Join(", ", u.BroadcastPatterns)));
            if (u.UnicastPatterns.Count > 0)
                fields.Add(new("Broadband", string.Join(", ", u.UnicastPatterns)));
            if (u.MmtPackageId is { } package)
                fields.Add(new("MMT package (USBD)", package));
            int k = 0;
            foreach (var c in u.Components ?? [])
            {
                fields.Add(new($"MMT component {(++k).ToString(inv)}", $"{c.Kind}, {c.RoleName}"
                    + (c.Name is { } cn ? $", \"{cn}\"" : "") + $", asset id {c.Id}" + (c.Protected ? ", PROTECTED, not decrypted" : "")));
            }
            if (sig.Mpd is null && u.Components is { Count: > 0 } comps)
                parts.AddRange(comps.Select(c => c.Kind + (c.Name is { } cn ? " " + cn : "")));
        }

        if (sig.Mpd is { } mpd)
        {
            if (mpd.Type is { } type)
                fields.Add(new("MPD", type + (mpd.AvailabilityStart is { } a ? ", available from " + a.ToString("u", inv) : "")));
            int i = 0;
            foreach (var comp in mpd.Components)
            {
                string text = Describe(comp, inv);
                fields.Add(new($"Component {++i}", text));
                parts.Add(Short(comp, inv));
            }
        }
        if (sig.Sessions is { } sessions)
        {
            foreach (var rs in sessions)
            {
                string where = rs.Destination is null ? "SLS session" : $"{(rs.Source is null ? "" : rs.Source + " → ")}{rs.Destination}:{rs.Port?.ToString(inv)}";
                foreach (var ls in rs.Channels)
                {
                    var bits = new List<string>();
                    if (ls.ContentType is { } ct) bits.Add(ct);
                    if (ls.RepId is { } rep) bits.Add("representation " + rep);
                    if (ls.Lang is { } lang) bits.Add(lang);
                    if (ls.RealTime == true) bits.Add("real time");
                    else if (ls.RealTime == false || ls.Files > 0) bits.Add($"files{(ls.Files > 0 ? $" ({ls.Files.ToString(inv)} listed)" : "")}");
                    if (ls.BandwidthKbps is long bw) bits.Add($"up to {bw.ToString(inv)} kbit/s");
                    if (ls.Repair) bits.Add("with repair flow");
                    fields.Add(new($"LCT TSI {ls.Tsi.ToString(inv)}", $"{where}: " + (bits.Count > 0 ? string.Join(", ", bits) : "no details")));
                }
            }
        }
        if (sig.Apps is { } apps)
        {
            int i = 0;
            foreach (var app in apps)
            {
                var bits = new List<string>();
                if (app.AppContextId is { } id) bits.Add(id);
                if (app.EntryPageUrl is { } page) bits.Add("entry page " + page);
                if (app.EntryPackageUrl is { } pkg) bits.Add("entry package " + pkg);
                if (app.BroadbandEntryPageUrl is { } bb) bits.Add("broadband " + bb);
                if (app.ValidUntil is { } until) bits.Add("until " + until.ToString("u", inv));
                fields.Add(new($"Application {++i}", string.Join(", ", bits)));
            }
            if (apps.Count > 0)
                parts.Add(apps.Count == 1 ? "1 app" : $"{apps.Count.ToString(inv)} apps");
        }
        foreach (var other in sig.Others)
            fields.Add(new("Also", other));
        foreach (var e in sig.Errors)
            fields.Add(new("Error", e));
    }

    private static string Short(AdaptationInfo c, CultureInfo inv)
    {
        var rep = c.Representations.MaxBy(r => r.Bandwidth ?? 0);
        string codec = Codec(rep?.Codecs ?? c.Codecs);
        string size = rep?.Width is int w && rep.Height is int h ? $" {w.ToString(inv)}x{h.ToString(inv)}" : "";
        string lang = c.Lang is { } l ? " " + l : "";
        return $"{c.Kind}{(codec.Length > 0 ? " " + codec : "")}{size}{lang}";
    }

    private static string Describe(AdaptationInfo c, CultureInfo inv)
    {
        var bits = new List<string> { c.Kind };
        if (c.MimeType is { } m) bits.Add(m);
        if (c.Lang is { } l) bits.Add(l);
        if (c.Roles.Count > 0) bits.Add("role " + string.Join("/", c.Roles));
        foreach (var r in c.Representations)
        {
            var rb = new List<string>();
            if ((r.Codecs ?? c.Codecs) is { } codec) rb.Add(codec);
            if (r.Width is int w && r.Height is int h) rb.Add($"{w.ToString(inv)}x{h.ToString(inv)}");
            if (r.FrameRate is { } fr) rb.Add(fr + " fps");
            if (r.SamplingRate is { } sr) rb.Add(sr + " Hz");
            if (r.Bandwidth is long bw) rb.Add($"{(bw / 1000.0).ToString("0", inv)} kbit/s");
            bits.Add($"representation {r.Id}: " + string.Join(" ", rb));
        }
        if (c.Protected)
            bits.Add("PROTECTED (" + string.Join(", ", c.Protection) + "), not decrypted");
        return string.Join(", ", bits);
    }

    /// <summary>A readable name for a DASH codecs string's first codec (or an MMT asset_type).</summary>
    internal static string Codec(string? codecs)
    {
        if (codecs is null) return "";
        string first = codecs.Split(',')[0].Trim();
        string fourcc = first.Split('.')[0];
        return fourcc switch
        {
            "hev1" or "hvc1" => "HEVC",
            "vvc1" or "vvi1" => "VVC",
            "avc1" or "avc3" => "AVC",
            "ac-4" => "AC-4",
            "mhm1" or "mha1" => "MPEG-H",
            "ec-3" => "E-AC-3",
            "mp4a" => "AAC",
            "stpp" => "IMSC1 captions",
            _ => fourcc,
        };
    }
}
