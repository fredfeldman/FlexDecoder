using System.Globalization;
using FlexDecoder.Core.Trunking;

namespace FlexDecoder.Modes.Dmr;

/// <summary>DMR Tier III trunking PDUs (ETSI TS 102 361-4).</summary>
public static class DmrTrunk
{
    public const string Protocol = "DMR Tier III";

    /// <summary>Announcement types of C_BCAST (TS 102 361-4 table 7.20).</summary>
    public static string AnnouncementName(int type) => type switch
    {
        0 => "Announce/withdraw TSCC",
        1 => "Call timer parameters",
        2 => "Vote now",
        3 => "Local time",
        4 => "Mass registration",
        5 => "Channel frequency",
        6 => "Adjacent site",
        7 => "General site parameters",
        _ => $"type {type}",
    };

    /// <summary>
    /// A CdefParms absolute frequency relationship (TS 102 361-4 clause 7.2.42, annex C.1.1.4), from
    /// the data bits of a CG_AP or BC_AP block (after its LB bit): LPCN, MS transmit and MS receive
    /// (downlink) frequencies. Null unless Cdeftype is 0.
    /// </summary>
    public static (int Lpcn, double MsTxHz, double MsRxHz, int ColourCode)? CdefParms(ReadOnlySpan<byte> blockBits)
    {
        if (blockBits.Length < 79 || DmrBits.Value(blockBits.Slice(15, 4)) != 0)
        {
            return null;
        }

        var p = blockBits.Slice(21, 58);
        var lpcn = DmrBits.Value(p[..12]);
        var txMhz = DmrBits.Value(p.Slice(12, 10));
        var txK = DmrBits.Value(p.Slice(22, 13));
        var rxMhz = DmrBits.Value(p.Slice(35, 10));
        var rxK = DmrBits.Value(p.Slice(45, 13));
        if (rxMhz == 0)
        {
            return null;
        }

        return (lpcn, (txMhz * 1e6) + (txK * 125.0), (rxMhz * 1e6) + (rxK * 125.0), DmrBits.Value(blockBits.Slice(11, 4)));
    }

    /// <summary>Encodes a CdefParms block's data bits (79, after LB), for tests and the encoder.</summary>
    public static byte[] CdefBlock(int opcode, int lpcn, double msTxHz, double msRxHz, int colourCode)
    {
        var b = new byte[79];
        DmrBits.Put(b.AsSpan(1, 6), opcode);
        DmrBits.Put(b.AsSpan(11, 4), colourCode);
        DmrBits.Put(b.AsSpan(21, 12), lpcn);
        var txMhz = (int)Math.Floor(msTxHz / 1e6);
        DmrBits.Put(b.AsSpan(33, 10), txMhz);
        DmrBits.Put(b.AsSpan(43, 13), (long)Math.Round((msTxHz - (txMhz * 1e6)) / 125));
        var rxMhz = (int)Math.Floor(msRxHz / 1e6);
        DmrBits.Put(b.AsSpan(56, 10), rxMhz);
        DmrBits.Put(b.AsSpan(66, 13), (long)Math.Round((msRxHz - (rxMhz * 1e6)) / 125));
        return b;
    }

    /// <summary>A channel grant (TS 102 361-4 clause 7.1.1.1.1): PV, TV, BTV, PD, TD and the duplex grants.</summary>
    public sealed record Grant(int Opcode, int Lpcn, int Slot, bool Group, bool Data, bool Emergency, int Target, int Source, double? MsRxHz, int? ColourCode)
    {
        public static Grant? Parse(DmrCsbk c, byte[]? mbc)
        {
            // 55 and 56 are multi-item grants with another layout; 56 is also BS_Dwn_Act in TS 102 361-2.
            if (!c.Standard || c.Opcode is < 48 or > 54)
            {
                return null;
            }

            var bits = DmrBits.FromBytes(c.Octets);
            var lpcn = DmrBits.Value(bits.AsSpan(16, 12));
            var slot = DmrBits.Value(bits.AsSpan(28, 1)) + 1;
            var emergency = DmrBits.Value(bits.AsSpan(30, 1)) == 1;
            double? rx = null;
            int? cc = null;
            if (lpcn == 0xFFF && mbc is not null && CdefParms(mbc) is { } abs)
            {
                lpcn = abs.Lpcn;
                rx = abs.MsRxHz;
                cc = abs.ColourCode;
            }

            if (lpcn == 0)
            {
                return null;
            }

            return new Grant(
                c.Opcode, lpcn, slot,
                Group: c.Opcode is 49 or 50 or 52,
                Data: c.Opcode is 51 or 52 or 54,
                emergency, c.Address(4), c.Address(7), rx, cc);
        }

        public string Channel => $"LPCN {Lpcn.ToString(CultureInfo.InvariantCulture)} slot {Slot.ToString(CultureInfo.InvariantCulture)}";

        public string Describe() => Channel + (MsRxHz is { } hz ? $" ({(hz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)} MHz)" : "");
    }

    /// <summary>Encodes a grant CSBK's ten octets, for tests and the encoder.</summary>
    public static byte[] GrantOctets(int opcode, int lpcn, int slot, bool emergency, int target, int source)
    {
        var b = new byte[80];
        DmrBits.Put(b.AsSpan(0, 1), 1);
        DmrBits.Put(b.AsSpan(2, 6), opcode);
        DmrBits.Put(b.AsSpan(16, 12), lpcn);
        DmrBits.Put(b.AsSpan(28, 1), slot - 1);
        DmrBits.Put(b.AsSpan(30, 1), emergency ? 1 : 0);
        DmrBits.Put(b.AsSpan(32, 24), target);
        DmrBits.Put(b.AsSpan(56, 24), source);
        return DmrBits.ToBytes(b);
    }

    /// <summary>Encodes a C_ALOHA CSBK's ten octets with the given system code.</summary>
    public static byte[] AlohaOctets(int sysCode, bool registration = false)
    {
        var b = new byte[80];
        DmrBits.Put(b.AsSpan(0, 1), 1);
        DmrBits.Put(b.AsSpan(2, 6), 25);
        DmrBits.Put(b.AsSpan(35, 1), registration ? 1 : 0);
        DmrBits.Put(b.AsSpan(40, 16), sysCode);
        return DmrBits.ToBytes(b);
    }

    /// <summary>Encodes a P_CLEAR CSBK's ten octets.</summary>
    public static byte[] ClearOctets(int lpcn, bool group, int target, int source)
    {
        var b = new byte[80];
        DmrBits.Put(b.AsSpan(0, 1), 1);
        DmrBits.Put(b.AsSpan(2, 6), 46);
        DmrBits.Put(b.AsSpan(16, 12), lpcn);
        DmrBits.Put(b.AsSpan(31, 1), group ? 1 : 0);
        DmrBits.Put(b.AsSpan(32, 24), target);
        DmrBits.Put(b.AsSpan(56, 24), source);
        return DmrBits.ToBytes(b);
    }
}

/// <summary>
/// The user's logical channel plan: "LPCN = MHz" per line ('#' starts a comment). Tier III
/// radios are programmed with it; a system puts it on the air only in absolute grants (LPCN 4095
/// with CG_AP) and C_BCAST channel frequency announcements, which are learned as they come.
/// </summary>
public sealed class DmrChannelPlan
{
    private readonly Dictionary<int, double> _configured = [];
    private readonly Dictionary<(string, int), double> _learned = [];
    private readonly Lock _lock = new();

    public DmrChannelPlan(string? text = null)
    {
        Load(text);
    }

    /// <summary>Lines that could not be read, for the settings page.</summary>
    public IReadOnlyList<string> Errors { get; private set; } = [];

    public void Load(string? text)
    {
        var errors = new List<string>();
        lock (_lock)
        {
            _configured.Clear();
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var line = raw.Split('#')[0].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var parts = line.Split(['=', ':', ' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 2
                    && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lpcn) && lpcn is > 0 and < 4095
                    && double.TryParse(parts[1].Replace("MHz", "", StringComparison.OrdinalIgnoreCase).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz)
                    && mhz is > 25 and < 1000)
                {
                    _configured[lpcn] = mhz * 1e6;
                }
                else
                {
                    errors.Add(raw.Trim());
                }
            }
        }

        Errors = errors;
    }

    public void Learn(string systemId, int lpcn, double hz)
    {
        lock (_lock)
        {
            _learned[(systemId, lpcn)] = hz;
        }
    }

    /// <summary>Downlink frequency of a logical channel: learned from the system first, else the configured plan.</summary>
    public double? Lookup(string systemId, int lpcn)
    {
        lock (_lock)
        {
            return _learned.TryGetValue((systemId, lpcn), out var hz) ? hz
                : _configured.TryGetValue(lpcn, out hz) ? hz
                : null;
        }
    }
}

/// <summary>
/// Reads DMR Tier III control channel activity for the <see cref="TrunkTracker"/>: the system
/// from C_ALOHA, C_BCAST and the CACH C_SYS_Parms; channel grants (with their frequency, from the
/// grant itself or the channel plan); C_BCAST channel frequency announcements; P_CLEAR on a
/// traffic channel; and the calls heard on traffic channels being followed.
/// </summary>
public sealed class DmrTrunkInterpreter(TrunkTracker tracker, DmrChannelPlan plan)
{
    public TrunkTracker Tracker => tracker;

    public DmrChannelPlan Plan => plan;

    /// <summary>System of each control channel frequency, from the last C_SYScode heard on it.</summary>
    private readonly Dictionary<double, string> _systemOf = [];
    private readonly Lock _lock = new();

    public static string SystemId(int sysCode16) => DmrSystemCode.SystemKey((sysCode16 >> 2) & 0x3FFF);

    /// <summary>Takes one activity heard on <paramref name="frequencyHz"/>. Returns the followed call a traffic channel activity belongs to.</summary>
    public TrunkCall? Handle(DmrActivity a, double frequencyHz, DateTimeOffset time)
    {
        tracker.Expire(time);
        switch (a.Kind)
        {
            case DmrActivityKind.SystemInfo when a.ShortLc is { Opcode: 2 } slc && slc.SystemCode14 is { } code14:
                {
                    // C_SYS_Parms: this is a TSCC.
                    var id = DmrSystemCode.SystemKey(code14);
                    Remember(frequencyHz, id);
                    tracker.ControlChannel(DmrTrunk.Protocol, id, slc.Describe(), frequencyHz, time);
                    return null;
                }

            case DmrActivityKind.Csbk when a.Csbk is { Standard: true } c:
                return Csbk(a, c, frequencyHz, time);

            case DmrActivityKind.VoiceCall:
            case DmrActivityKind.Data:
                return tracker.TrafficActivity(frequencyHz, a.Slot, time, a.Source, a.Privacy, a.TalkerAlias);
        }

        return null;
    }

    private TrunkCall? Csbk(DmrActivity a, DmrCsbk c, double frequencyHz, DateTimeOffset time)
    {
        var bits = DmrBits.FromBytes(c.Octets);
        switch (c.Opcode)
        {
            case 25:
            case 40:
                {
                    var sys = DmrBits.Value(bits.AsSpan(40, 16));
                    var id = SystemId(sys);
                    Remember(frequencyHz, id);
                    tracker.ControlChannel(DmrTrunk.Protocol, id, DmrSystemCode.Describe(sys), frequencyHz, time);
                    if (c.Opcode == 40 && DmrBits.Value(bits.AsSpan(16, 5)) == 5 && a.MbcBits is { } mbc && DmrTrunk.CdefParms(mbc) is { } cdef)
                    {
                        plan.Learn(id, cdef.Lpcn, cdef.MsRxHz);
                        tracker.ChannelKnown(DmrTrunk.Protocol, id, $"LPCN {cdef.Lpcn}", time);
                    }

                    return null;
                }

            case 46:
                // P_CLEAR on a traffic channel: the call there is over.
                tracker.ChannelCleared(frequencyHz, a.Slot, time);
                return null;
        }

        // Repeated grants matter too: they keep the traffic channel open.
        if (DmrTrunk.Grant.Parse(c, a.MbcBits) is not { } g)
        {
            return null;
        }

        string system;
        lock (_lock)
        {
            system = _systemOf.TryGetValue(frequencyHz, out var s) ? s : $"{(frequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture)} MHz";
        }

        var hz = g.MsRxHz;
        if (hz is { } learned)
        {
            plan.Learn(system, g.Lpcn, learned);
            tracker.ChannelKnown(DmrTrunk.Protocol, system, $"LPCN {g.Lpcn}", time);
        }
        else
        {
            hz = plan.Lookup(system, g.Lpcn);
        }

        tracker.Grant(new TrunkGrant(
            DmrTrunk.Protocol, system, g.Target, g.Group, g.Source,
            g.Data ? "Data" : c.Opcode == 50 ? "Broadcast voice" : "Voice",
            g.Channel, hz, g.Slot, g.Emergency, Encrypted: false, time));
        return null;
    }

    private void Remember(double frequencyHz, string id)
    {
        lock (_lock)
        {
            _systemOf[frequencyHz] = id;
        }
    }
}
