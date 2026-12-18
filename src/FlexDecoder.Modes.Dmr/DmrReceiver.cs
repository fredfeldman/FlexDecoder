using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;

namespace FlexDecoder.Modes.Dmr;

public enum DmrActivityKind
{
    /// <summary>A voice call, reported when it ends. The voice itself is never decoded.</summary>
    VoiceCall,

    /// <summary>A data transfer: header and its blocks, or a header alone.</summary>
    Data,

    /// <summary>A CSBK, or an MBC (header with its blocks).</summary>
    Csbk,

    /// <summary>System parameters from the CACH short LC.</summary>
    SystemInfo,
}

/// <summary>Something heard on a DMR channel.</summary>
public sealed class DmrActivity
{
    public required DmrActivityKind Kind { get; init; }

    /// <summary>TDMA slot 1 or 2 when the CACH or a direct mode SYNC told it; null otherwise.</summary>
    public int? Slot { get; init; }

    public int? ColourCode { get; set; }

    /// <summary>Sent by a repeater or base station (BS SYNC) rather than a radio.</summary>
    public bool FromBaseStation { get; init; }

    public int? Source { get; set; }

    public int? Destination { get; set; }

    public bool? Group { get; set; }

    /// <summary>"Group voice", "Short data", a CSBK's name, …</summary>
    public string Type { get; set; } = "";

    public bool Emergency { get; set; }

    /// <summary>Privacy (encryption) in use. Nothing encrypted is ever decrypted.</summary>
    public bool Privacy { get; set; }

    public int Priority { get; set; }

    public bool Broadcast { get; set; }

    public bool OpenVoiceCallMode { get; set; }

    /// <summary>The call was joined after its start (no voice LC header heard).</summary>
    public bool LateEntry { get; set; }

    /// <summary>A terminator with LC ended the call (rather than the signal stopping).</summary>
    public bool Terminated { get; set; }

    public long StartSample { get; set; }

    public long EndSample { get; set; }

    public string? TalkerAlias { get; set; }

    public (int Error, double Latitude, double Longitude)? Position { get; set; }

    public string? Text { get; set; }

    public DmrCsbk? Csbk { get; init; }

    /// <summary>The data bits of an MBC's blocks after its header (95 per intermediate block, 79 in the last), or null.</summary>
    public byte[]? MbcBits { get; init; }

    /// <summary>The same CSBK or system parameters came within the last 30 s.</summary>
    public bool Repeat { get; init; }

    public DmrShortLc? ShortLc { get; init; }

    public DmrDataHeader? DataHeader { get; init; }

    /// <summary>Data CRC: true good, false bad, null not checked (no data blocks, or blocks missing).</summary>
    public bool? CrcOk { get; set; }

    public List<KeyValuePair<string, string>> Fields { get; } = [];

    public List<string> Raw { get; } = [];

    public double? SnrDb { get; set; }

    /// <summary>Voice bursts whose EMB decoded cleanly with the call's colour code: a call heard only this way needs a few.</summary>
    internal int Evidence { get; set; }
}

/// <summary>
/// DMR layer 2 (ETSI TS 102 361-1, -2, -3 and -4): takes the bursts the demodulator finds,
/// works out each one's slot from the CACH (or the direct mode SYNC), reads slot types, voice
/// headers and terminators, embedded signalling, CSBKs, MBCs, data headers and their blocks, and
/// the CACH short LC, and reports calls, data, CSBKs and system parameters. Voice bits are never
/// touched: AMBE+2 is not decoded, and encrypted content is only flagged, never attacked.
/// </summary>
public sealed class DmrReceiver
{
    /// <summary>A call with nothing heard on its slot for this long has ended.</summary>
    private const double CallTimeoutSeconds = 1.0;

    /// <summary>The demodulator drops its slot clock after this long without a burst that decodes.</summary>
    private const double UnlockSeconds = 1.5;

    private readonly DmrDemodulator _demod;
    private readonly List<DmrBurst> _bursts = [];
    private readonly SlotState[] _slots = [new(), new()];
    private readonly int?[] _phaseSlot = new int?[2];
    private readonly List<byte[]> _shortLc = [];
    private readonly Dictionary<string, long> _recent = [];
    private long _bsUntil = -1;
    private long _lastGood = -1;
    private int _lastShortLc = -1;

    public DmrReceiver(double sampleRate)
    {
        _demod = new DmrDemodulator(sampleRate);
    }

    public double SampleRate => _demod.SampleRate;

    public long Samples => _demod.Samples;

    public bool Synced => _demod.Locked;

    public long Bursts { get; private set; }

    public long GoodBursts { get; private set; }

    public double? SnrDb { get; private set; }

    public int? ColourCode { get; private set; }

    /// <summary>The last C_SYS_Parms or P_SYS_Parms short LC.</summary>
    public DmrShortLc? SystemParameters { get; private set; }

    /// <summary>A call is open on either slot.</summary>
    public bool InCall => _slots.Any(s => s.Call is not null);

    public void Process(ReadOnlySpan<float> iq, List<DmrActivity> output)
    {
        _bursts.Clear();
        _demod.Process(iq, _bursts);
        foreach (var b in _bursts)
        {
            Handle(b, output);
        }

        var now = _demod.Samples;
        for (var p = 0; p < 2; p++)
        {
            Expire(p, now, output);
        }

        if (_demod.Locked && _lastGood >= 0 && now - _lastGood > UnlockSeconds * SampleRate)
        {
            _demod.Unlock();
            _lastGood = -1;
        }
    }

    public void Flush(List<DmrActivity> output)
    {
        for (var p = 0; p < 2; p++)
        {
            EndCall(p, output, terminated: false);
            _slots[p].Data = null;
            _slots[p].Mbc = null;
            _slots[p].Superframe = -1;
        }

        _demod.Unlock();
        _lastGood = -1;
        _shortLc.Clear();
    }

    private sealed class SlotState
    {
        public DmrActivity? Call;
        public long CallLast;
        public DmrTalkerAlias Alias { get; } = new();

        /// <summary>Position in the voice superframe of the last burst (0 = A), −1 when none is running.</summary>
        public int Superframe = -1;
        public readonly byte[] Embedded = new byte[128];
        public int EmbeddedParts;

        public DataTransfer? Data;
        public MbcTransfer? Mbc;
        public bool PendingPrivacy;
        public long PendingPrivacyAt;

        /// <summary>Last call ended, to ignore the terminators a repeater repeats.</summary>
        public (int? Src, int? Dst, long At)? Ended;
    }

    private sealed class DataTransfer
    {
        public required DmrDataHeader Header;
        public required DmrActivity Activity;
        public int Expected;
        public readonly List<(int Rate, byte[] Bits)> Blocks = [];
        public long Last;
    }

    private sealed class MbcTransfer
    {
        public required DmrCsbk Header;
        public readonly List<byte[]> Blocks = [];
        public long Last;
    }

    private int _generation = -1;

    private void Handle(DmrBurst b, List<DmrActivity> output)
    {
        Bursts++;
        var p = b.Phase;
        if (b.Generation != _generation)
        {
            // A new slot clock: phases no longer match the slots of the old one.
            _generation = b.Generation;
            for (var q = 0; q < 2; q++)
            {
                EndCall(q, output, terminated: false);
                _slots[q].Data = null;
                _slots[q].Mbc = null;
                _slots[q].Superframe = -1;
                _phaseSlot[q] = null;
            }

            _shortLc.Clear();
        }

        if (Dmr.IsBs(b.Sync))
        {
            _bsUntil = b.Sample + (long)(UnlockSeconds * SampleRate);
        }

        // Slot number: direct mode SYNC names it; on a repeater the CACH's TC bit does.
        if (Dmr.DirectSlot(b.Sync) is { } direct)
        {
            _phaseSlot[p] = direct;
            _phaseSlot[p ^ 1] = 3 - direct;
        }
        else if (b.Sample <= _bsUntil)
        {
            Cach(b, p);
        }

        if (b.SnrDb is { } snr)
        {
            SnrDb = snr;
        }

        var s = _slots[p];
        if (Dmr.IsData(b.Sync))
        {
            s.Superframe = -1;
            DataBurst(b, p, output);
            return;
        }

        if (Dmr.IsVoice(b.Sync))
        {
            Good(b);
            VoiceBurst(b, p, 0, output);
            return;
        }

        // No SYNC: a voice burst B to F if a superframe is running on this slot.
        if (s.Superframe is >= 0 and < 5)
        {
            VoiceBurst(b, p, s.Superframe + 1, output);
        }
        else if (s.Superframe == 5 && s.Call is not null)
        {
            // Burst A with its SYNC lost.
            VoiceBurst(b, p, 0, output);
        }
    }

    private void Good(DmrBurst b)
    {
        GoodBursts++;
        _lastGood = b.Sample;
    }

    // ---- CACH: TACT and short LC, TS 102 361-1 clauses 6.3 and 9.1.4, annex B.2.3 ----

    private static readonly int[] TactPositions = [0, 4, 8, 12, 14, 18, 22];
    private static readonly int[] PayloadPositions = [1, 2, 3, 5, 6, 7, 9, 10, 11, 13, 15, 16, 17, 19, 20, 21, 23];

    private void Cach(DmrBurst b, int p)
    {
        var w = 0;
        foreach (var i in TactPositions)
        {
            w = (w << 1) | b.CachBits[i];
        }

        if (!DmrFec.Hamming743.TryCorrect(ref w, out _))
        {
            return;
        }

        var tc = (w >> 5) & 1;
        var lcss = (w >> 3) & 3;
        _phaseSlot[p] = tc + 1;
        _phaseSlot[p ^ 1] = 2 - tc;

        var fragment = new byte[17];
        for (var k = 0; k < 17; k++)
        {
            fragment[k] = b.CachBits[PayloadPositions[k]];
        }

        // LCSS: 01 first fragment, 11 continuation, 10 last; a short LC takes four.
        switch (lcss)
        {
            case 1:
                _shortLc.Clear();
                _shortLc.Add(fragment);
                break;
            case 3 when _shortLc.Count is > 0 and < 3:
                _shortLc.Add(fragment);
                break;
            case 2 when _shortLc.Count == 3:
                _shortLc.Add(fragment);
                ShortLc(b);
                _shortLc.Clear();
                break;
            default:
                _shortLc.Clear();
                break;
        }
    }

    private readonly List<DmrActivity> _pendingSystem = [];

    private void ShortLc(DmrBurst b)
    {
        var rx = new byte[68];
        for (var f = 0; f < 4; f++)
        {
            _shortLc[f].CopyTo(rx, f * 17);
        }

        var slc = new byte[28];
        if (!DmrFec.DecodeShortLc(rx, slc))
        {
            return;
        }

        var opcode = DmrBits.Value(slc.AsSpan(0, 4));
        var data = DmrBits.Value(slc.AsSpan(4, 24));
        var lc = new DmrShortLc(opcode, data);
        if (opcode is not (2 or 3))
        {
            return;
        }

        SystemParameters = lc;
        var value = (opcode << 24) | data;
        var repeat = value == _lastShortLc;
        _lastShortLc = value;
        var a = new DmrActivity
        {
            Kind = DmrActivityKind.SystemInfo,
            FromBaseStation = true,
            ShortLc = lc,
            Type = opcode == 2 ? "Control channel system parameters" : "Payload channel system parameters",
            Repeat = repeat || IsRecent("slc" + value.ToString(CultureInfo.InvariantCulture), b.Sample),
            StartSample = b.Sample,
            EndSample = b.Sample,
            ColourCode = ColourCode,
        };
        a.Fields.Add(new("System", lc.Describe()));
        a.Raw.Add($"Short LC opcode {opcode}: {data:X6}");
        _pendingSystem.Add(a);
    }

    /// <summary>True when the key was seen within 30 s; notes it now.</summary>
    private bool IsRecent(string key, long sample)
    {
        var window = (long)(30 * SampleRate);
        if (_recent.Count > 2000)
        {
            foreach (var old in _recent.Where(kv => sample - kv.Value > window).Select(kv => kv.Key).ToList())
            {
                _recent.Remove(old);
            }
        }

        var recent = _recent.TryGetValue(key, out var at) && sample - at <= window && sample >= at;
        _recent[key] = sample;
        return recent;
    }

    private DmrActivity NewActivity(DmrActivityKind kind, DmrBurst b, int p, int? cc) => new()
    {
        Kind = kind,
        Slot = _phaseSlot[p],
        ColourCode = cc,
        FromBaseStation = Dmr.IsBs(b.Sync) || b.Sample <= _bsUntil,
        StartSample = b.Sample,
        EndSample = b.Sample,
        SnrDb = SnrDb,
    };

    // ---- Voice superframes ----

    private void VoiceBurst(DmrBurst b, int p, int position, List<DmrActivity> output)
    {
        var s = _slots[p];
        s.Superframe = position;
        if (position == 0)
        {
            s.EmbeddedParts = 0;
        }

        int? cc = null;
        if (position > 0)
        {
            var emb = Dmr.EmbWord(b.Bits);
            if (!DmrFec.Qr1676.TryCorrect(ref emb, out var embErrors) || embErrors > 1 || (s.Call?.ColourCode is { } known && known != ((emb >> 12) & 0xF)))
            {
                // Not a voice burst after all, or too damaged: the superframe goes on by the clock.
                s.EmbeddedParts = 0;
                return;
            }

            Good(b);
            cc = (emb >> 12) & 0xF;
            ColourCode = cc;
            var pi = ((emb >> 11) & 1) == 1;
            var lcss = (emb >> 9) & 3;
            if (pi)
            {
                s.PendingPrivacy = true;
                s.PendingPrivacyAt = b.Sample;
            }

            if (position is >= 1 and <= 4)
            {
                Embedded(b, p, position, lcss);
            }
        }

        var call = s.Call ?? StartCall(b, p, cc, late: true);
        call.ColourCode ??= cc;
        if (position > 0)
        {
            call.Evidence++;
        }

        s.CallLast = b.Sample;
        call.EndSample = b.Sample;
        if (s.PendingPrivacy)
        {
            call.Privacy = true;
        }

        if (b.SnrDb is { } snr)
        {
            call.SnrDb = snr;
        }
    }

    private void Embedded(DmrBurst b, int p, int position, int lcss)
    {
        var s = _slots[p];

        // LCSS: B first fragment (01), C and D continuation (11), E last (10).
        var expected = position switch { 1 => 1, 4 => 2, _ => 3 };
        if (lcss != expected || s.EmbeddedParts != position - 1)
        {
            s.EmbeddedParts = 0;
            return;
        }

        Dmr.EmbeddedBits(b.Bits).CopyTo(s.Embedded.AsSpan((position - 1) * 32));
        s.EmbeddedParts = position;
        if (position != 4)
        {
            return;
        }

        s.EmbeddedParts = 0;
        var lc72 = new byte[72];
        if (!DmrFec.DecodeEmbeddedLc(s.Embedded, lc72))
        {
            return;
        }

        var lc = DmrLc.FromBits(lc72);
        if (s.Call is { } call)
        {
            ApplyLc(call, lc, s);
        }
    }

    private DmrActivity StartCall(DmrBurst b, int p, int? cc, bool late)
    {
        var s = _slots[p];
        var call = NewActivity(DmrActivityKind.VoiceCall, b, p, cc);
        call.LateEntry = late;
        call.Type = "Voice";
        s.Call = call;
        s.CallLast = b.Sample;
        s.Alias.Clear();

        // A PI header just before the call says it is encrypted.
        if (s.PendingPrivacy && b.Sample - s.PendingPrivacyAt > 2 * SampleRate)
        {
            s.PendingPrivacy = false;
        }

        return call;
    }

    private static void ApplyLc(DmrActivity call, DmrLc lc, SlotState s)
    {
        if (lc.IsVoiceUser)
        {
            if (call.Source is { } src && call.Destination is { } dst && (src != lc.Source || dst != lc.Destination))
            {
                // A different talker on a call already open: noted, the call stays as it began.
                call.Raw.Add("LC " + lc.Hex + " (another talker)");
                return;
            }

            call.Source = lc.Source;
            call.Destination = lc.Destination;
            call.Group = lc.IsGroup;
            call.Type = lc.IsGroup ? "Group voice" : "Private voice";
            var o = lc.Options;
            call.Emergency |= o.Emergency;
            call.Privacy |= o.Privacy;
            call.Broadcast |= o.Broadcast;
            call.OpenVoiceCallMode |= o.OpenVoiceCallMode;
            call.Priority = Math.Max(call.Priority, o.Priority);
            return;
        }

        if (lc.Standard && lc.Flco is >= 4 and <= 7)
        {
            s.Alias.Add(lc);
            if (s.Alias.Text is { Length: > 0 } alias)
            {
                call.TalkerAlias = alias;
            }

            return;
        }

        if (lc.Gps is { } gps)
        {
            call.Position = gps;
            return;
        }

        if (!call.Raw.Contains("LC " + lc.Hex))
        {
            call.Raw.Add("LC " + lc.Hex);
            if (!lc.Standard && call.Raw.Count < 20)
            {
                call.Fields.Add(new("Manufacturer LC", lc.Name));
            }
        }
    }

    private void EndCall(int p, List<DmrActivity> output, bool terminated)
    {
        var s = _slots[p];
        if (s.Call is not { } call)
        {
            return;
        }

        call.Terminated = terminated;
        s.Call = null;
        s.Superframe = -1;
        s.PendingPrivacy = false;

        // A call with no LC heard is reported only when enough of its voice bursts checked.
        if (call.Source is null && call.Evidence < 3)
        {
            return;
        }

        s.Ended = (call.Source, call.Destination, call.EndSample);
        output.Add(call);
    }

    private void Expire(int p, long now, List<DmrActivity> output)
    {
        var s = _slots[p];
        var timeout = (long)(CallTimeoutSeconds * SampleRate);
        if (s.Call is not null && now - s.CallLast > timeout)
        {
            EndCall(p, output, terminated: false);
        }

        if (s.Data is { } d && now - d.Last > timeout)
        {
            FinishData(p, output);
        }

        if (s.Mbc is { } m && now - m.Last > timeout)
        {
            s.Mbc = null;
        }

        if (_pendingSystem.Count > 0)
        {
            output.AddRange(_pendingSystem);
            _pendingSystem.Clear();
        }
    }

    // ---- General data bursts ----

    private void DataBurst(DmrBurst b, int p, List<DmrActivity> output)
    {
        var st = Dmr.SlotTypeWord(b.Bits);
        if (!DmrFec.Golay2008.TryCorrect(ref st, out _))
        {
            return;
        }

        var cc = (st >> 16) & 0xF;
        var dt = (DmrDataType)((st >> 12) & 0xF);
        var info = Dmr.InfoBits(b.Bits);
        var s = _slots[p];
        switch (dt)
        {
            case DmrDataType.Idle:
                Good(b);
                ColourCode = cc;
                return;
            case DmrDataType.Rate34Data:
                {
                    var bits = new byte[144];
                    var metric = DmrFec.DecodeTrellis34(b.InfoSymbols, bits);
                    if (metric > 1.0)
                    {
                        return;
                    }

                    Good(b);
                    ColourCode = cc;
                    DataBlock(b, p, 8, bits, output);
                    return;
                }

            case DmrDataType.Rate1Data:
                {
                    var bits = new byte[192];
                    DmrFec.DecodeRate1(info, bits);
                    Good(b);
                    ColourCode = cc;
                    DataBlock(b, p, 10, bits, output);
                    return;
                }
        }

        var block = new byte[96];
        if (!DmrFec.DecodeBptc19696(info, block, out _))
        {
            return;
        }

        Good(b);
        ColourCode = cc;
        switch (dt)
        {
            case DmrDataType.PiHeader:
                if (CheckCrc(block, DmrFec.MaskPiHeader))
                {
                    s.PendingPrivacy = true;
                    s.PendingPrivacyAt = b.Sample;
                    if (s.Call is { } c)
                    {
                        c.Privacy = true;
                    }
                }

                return;
            case DmrDataType.VoiceLcHeader:
            case DmrDataType.TerminatorWithLc:
                FullLc(b, p, cc, block, dt == DmrDataType.TerminatorWithLc, output);
                return;
            case DmrDataType.Csbk:
                if (CheckCrc(block, DmrFec.MaskCsbk))
                {
                    var csbk = new DmrCsbk(DmrBits.ToBytes(block.AsSpan(0, 80)));
                    Control(b, p, cc, csbk, null, output);
                }

                return;
            case DmrDataType.MbcHeader:
                if (CheckCrc(block, DmrFec.MaskMbcHeader))
                {
                    s.Mbc = new MbcTransfer { Header = new DmrCsbk(DmrBits.ToBytes(block.AsSpan(0, 80))), Last = b.Sample };
                }

                return;
            case DmrDataType.MbcContinuation:
                MbcBlock(b, p, cc, block, output);
                return;
            case DmrDataType.DataHeader:
                if (CheckCrc(block, DmrFec.MaskDataHeader))
                {
                    DataHeader(b, p, cc, new DmrDataHeader(DmrBits.ToBytes(block.AsSpan(0, 80))), output);
                }

                return;
            case DmrDataType.Rate12Data:
                DataBlock(b, p, 7, block, output);
                return;
            case DmrDataType.Usbd:
                if (CheckCrc(block, DmrFec.MaskUsbd))
                {
                    var a = NewActivity(DmrActivityKind.Data, b, p, cc);
                    var service = DmrBits.Value(block.AsSpan(0, 4));
                    a.Type = "Unified single block data";
                    a.Fields.Add(new("Service", service == 0 ? "Location (LIP)" : $"type {service}"));
                    a.Raw.Add(Convert.ToHexString(DmrBits.ToBytes(block.AsSpan(0, 80))));
                    a.CrcOk = true;
                    output.Add(a);
                }

                return;
        }
    }

    private static bool CheckCrc(ReadOnlySpan<byte> block96, int mask) =>
        (DmrFec.CrcCcitt(block96[..80]) ^ mask) == DmrBits.Value(block96.Slice(80, 16));

    private void FullLc(DmrBurst b, int p, int cc, byte[] block, bool terminator, List<DmrActivity> output)
    {
        var s = _slots[p];
        var cw = DmrBits.ToBytes(block);
        var mask = terminator ? 0x99 : 0x96;
        for (var i = 9; i < 12; i++)
        {
            cw[i] ^= (byte)mask;
        }

        if (DmrFec.ReedSolomonCheck(cw) < 0)
        {
            return;
        }

        var lc = new DmrLc(cw[..9]);
        s.Superframe = -1;
        if (lc.IsTerminatorData)
        {
            // Terminator Data LC ends a data transfer (TS 102 361-3); nothing more to report.
            if (s.Data is not null)
            {
                FinishData(p, output);
            }

            return;
        }

        if (!terminator)
        {
            if (s.Call is { } open && (open.Source != lc.Source || open.Destination != lc.Destination) && lc.IsVoiceUser)
            {
                EndCall(p, output, terminated: false);
            }

            var call = s.Call ?? StartCall(b, p, cc, late: false);
            call.LateEntry = false;
            ApplyLc(call, lc, s);
            s.CallLast = b.Sample;
            call.EndSample = b.Sample;
            if (s.PendingPrivacy)
            {
                call.Privacy = true;
            }

            return;
        }

        if (s.Call is { } c)
        {
            ApplyLc(c, lc, s);
            c.EndSample = b.Sample;
            EndCall(p, output, terminated: true);
            return;
        }

        // A terminator alone: the end of a call missed until now, unless it repeats one just ended.
        if (s.Ended is { } e && b.Sample - e.At < 3 * SampleRate && (!lc.IsVoiceUser || (e.Src == lc.Source && e.Dst == lc.Destination)))
        {
            s.Ended = (e.Src, e.Dst, b.Sample);
            return;
        }

        if (!lc.IsVoiceUser)
        {
            return;
        }

        var only = StartCall(b, p, cc, late: true);
        ApplyLc(only, lc, s);
        only.Fields.Add(new("Heard", "terminator only"));
        EndCall(p, output, terminated: true);
    }

    private void MbcBlock(DmrBurst b, int p, int cc, byte[] block, List<DmrActivity> output)
    {
        var s = _slots[p];
        if (s.Mbc is not { } m)
        {
            return;
        }

        m.Blocks.Add(block);
        m.Last = b.Sample;
        var last = block[0] == 1;
        if (!last)
        {
            if (m.Blocks.Count > 3)
            {
                s.Mbc = null;
            }

            return;
        }

        s.Mbc = null;

        // The last block's CRC covers every block after the header (TS 102 361-1 clause 7.2.0).
        var all = new List<byte>();
        foreach (var blk in m.Blocks.Take(m.Blocks.Count - 1))
        {
            all.AddRange(blk);
        }

        all.AddRange(block.AsSpan(0, 80).ToArray());
        if (DmrFec.CrcCcitt(all.ToArray()) != DmrBits.Value(block.AsSpan(80, 16)))
        {
            return;
        }

        // Data bits: each block less its LB bit; the last also less its CRC.
        var bits = new List<byte>();
        foreach (var blk in m.Blocks.Take(m.Blocks.Count - 1))
        {
            bits.AddRange(blk.AsSpan(1, 95).ToArray());
        }

        bits.AddRange(block.AsSpan(1, 79).ToArray());
        Control(b, p, cc, m.Header, [.. bits], output);
    }

    private void Control(DmrBurst b, int p, int cc, DmrCsbk csbk, byte[]? mbc, List<DmrActivity> output)
    {
        var key = "csbk" + (_phaseSlot[p] ?? p) + csbk.Hex + (mbc is null ? "" : Convert.ToHexString(DmrBits.ToBytes(mbc.AsSpan(0, mbc.Length / 8 * 8))));
        var a = new DmrActivity
        {
            Kind = DmrActivityKind.Csbk,
            Slot = _phaseSlot[p],
            ColourCode = cc,
            FromBaseStation = Dmr.IsBs(b.Sync),
            StartSample = b.Sample,
            EndSample = b.Sample,
            SnrDb = SnrDb,
            Csbk = csbk,
            MbcBits = mbc,
            Repeat = IsRecent(key, b.Sample),
            Type = csbk.Name,
        };
        DescribeCsbk(a, csbk, mbc);
        a.Raw.Add((mbc is null ? "CSBK " : "MBC ") + csbk.Hex + (mbc is null ? "" : " + " + mbc.Length + " bits"));
        output.Add(a);
    }

    /// <summary>Addresses and the main fields of the CSBKs of TS 102 361-2 and -4.</summary>
    internal static void DescribeCsbk(DmrActivity a, DmrCsbk c, byte[]? mbc)
    {
        if (!c.Standard)
        {
            a.Fields.Add(new("Feature set", $"manufacturer FID 0x{c.Fid:X2}, not decoded"));
            return;
        }

        var bits = DmrBits.FromBytes(c.Octets);
        switch (c.Opcode)
        {
            case 0x3D:
                a.Group = (c.Octets[2] & 0x40) != 0;
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                a.Fields.Add(new("Blocks to follow", c.Octets[3].ToString(CultureInfo.InvariantCulture)));
                a.Fields.Add(new("Content", (c.Octets[2] & 0x80) != 0 ? "data" : "CSBK"));
                break;
            case 4:
            case 5:
                a.Group = false;
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                a.Emergency = (c.Octets[2] & 0x80) != 0;
                a.Privacy = (c.Octets[2] & 0x40) != 0;
                break;
            case 0x26:
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                a.Fields.Add(new("Reason", $"0x{c.Octets[3]:X2}"));
                break;
            case 0x38 when c.Octets[2] == 0 && c.Octets[3] == 0:
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                break;
            case 25:
                {
                    var sys = DmrBits.Value(bits.AsSpan(40, 16));
                    a.Fields.Add(new("System", DmrSystemCode.Describe(sys)));
                    a.Fields.Add(new("Registration", DmrBits.Value(bits.AsSpan(35, 1)) == 1 ? "required" : "not required"));
                    a.Fields.Add(new("Version", DmrBits.Value(bits.AsSpan(19, 3)).ToString(CultureInfo.InvariantCulture)));
                    var ms = DmrBits.Value(bits.AsSpan(56, 24));
                    if (ms != 0)
                    {
                        a.Destination = ms;
                    }

                    break;
                }

            case 40:
                {
                    var type = DmrBits.Value(bits.AsSpan(16, 5));
                    a.Fields.Add(new("Announcement", DmrTrunk.AnnouncementName(type)));
                    a.Fields.Add(new("System", DmrSystemCode.Describe(DmrBits.Value(bits.AsSpan(40, 16)))));
                    break;
                }

            case >= 48 and <= 56 when !(c.Opcode == 56 && c.Octets[2] == 0 && c.Octets[3] == 0):
                {
                    var g = DmrTrunk.Grant.Parse(c, mbc);
                    if (g is null)
                    {
                        break;
                    }

                    a.Destination = g.Target;
                    a.Source = g.Source;
                    a.Group = g.Group;
                    a.Emergency = g.Emergency;
                    a.Fields.Add(new("Channel", g.Describe()));
                    break;
                }

            case 46:
                a.Group = DmrBits.Value(bits.AsSpan(31, 1)) == 1;
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                a.Fields.Add(new("Channel", "LPCN " + DmrBits.Value(bits.AsSpan(16, 12)).ToString(CultureInfo.InvariantCulture)));
                break;
            case 28:
            case 30:
            case 32:
            case 33:
            case 34:
            case 35:
            case 42:
            case 47:
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                break;
            case 26:
            case 27:
            case 36:
            case 37:
                a.Destination = c.Address(4);
                a.Source = c.Address(7);
                break;
        }
    }

    // ---- Packet data, TS 102 361-1 clause 9.2 and TS 102 361-3 ----

    private void DataHeader(DmrBurst b, int p, int cc, DmrDataHeader h, List<DmrActivity> output)
    {
        var s = _slots[p];
        if (s.Data is not null)
        {
            FinishData(p, output);
        }

        var a = NewActivity(DmrActivityKind.Data, b, p, cc);
        a.Source = h.Source;
        a.Destination = h.Destination;
        a.Group = h.Group;
        a.Type = h.FormatName;
        a.Raw.Add("Header " + h.Hex);
        a.Fields.Add(new("Format", h.FormatName));
        if (h.Format is 1 or 2 or 3 or 0x0D or 0x0E)
        {
            a.Fields.Add(new("Service", h.SapName));
        }

        if (h.Format == 0)
        {
            a.Fields.Add(new("UDT format", DmrText.UdtFormatName(h.UdtFormat)));
            a.Fields.Add(new("UDT opcode", h.UdtOpcode.ToString(CultureInfo.InvariantCulture)));
        }

        if (h.Format == 0x0D)
        {
            a.Fields.Add(new("Data format", DmrText.DefinedDataFormatName(h.DefinedDataFormat)));
        }

        if (h.IsStatus)
        {
            a.Type = "Status";
            a.Fields.Add(new("Status", h.StatusValue.ToString(CultureInfo.InvariantCulture)));
        }

        // Response headers with no blocks, status and proprietary headers stand alone.
        if (h.BlocksToFollow == 0)
        {
            output.Add(a);
            return;
        }

        s.Data = new DataTransfer { Header = h, Activity = a, Expected = h.BlocksToFollow, Last = b.Sample };
    }

    private void DataBlock(DmrBurst b, int p, int rate, byte[] bits, List<DmrActivity> output)
    {
        var s = _slots[p];
        if (s.Data is not { } d)
        {
            return;
        }

        d.Blocks.Add((rate, bits));
        d.Last = b.Sample;
        d.Activity.EndSample = b.Sample;
        if (d.Blocks.Count >= d.Expected)
        {
            FinishData(p, output);
        }
    }

    private void FinishData(int p, List<DmrActivity> output)
    {
        var s = _slots[p];
        if (s.Data is not { } d)
        {
            return;
        }

        s.Data = null;
        var a = d.Activity;
        var h = d.Header;
        if (d.Blocks.Count < d.Expected)
        {
            a.CrcOk = null;
            a.Fields.Add(new("Blocks", $"{d.Blocks.Count} of {d.Expected} heard"));
            output.Add(a);
            return;
        }

        if (h.Format == 0)
        {
            Udt(d, a);
            output.Add(a);
            return;
        }

        // User data of every block, the confirmed blocks' serial numbers and CRC-9s checked.
        var octets = new List<byte>();
        var blockErrors = 0;
        foreach (var (rate, bits) in d.Blocks)
        {
            if (h.Confirmed)
            {
                var serial = DmrBits.Value(bits.AsSpan(0, 7));
                var crc9 = DmrBits.Value(bits.AsSpan(7, 9));
                var mask = rate switch { 7 => DmrFec.MaskRate12, 8 => DmrFec.MaskRate34, _ => DmrFec.MaskRate1 };
                if ((DmrFec.Crc9(bits.AsSpan(16), serial) ^ mask) != crc9)
                {
                    blockErrors++;
                }

                octets.AddRange(DmrBits.ToBytes(bits.AsSpan(16)));
            }
            else
            {
                octets.AddRange(DmrBits.ToBytes(bits));
            }
        }

        if (octets.Count < 4)
        {
            output.Add(a);
            return;
        }

        var all = octets.ToArray();
        var body = all[..^4];
        var sent = (uint)(all[^4] | (all[^3] << 8) | (all[^2] << 16) | (all[^1] << 24));
        a.CrcOk = DmrFec.Crc32(body) == sent && blockErrors == 0;
        if (blockErrors > 0)
        {
            a.Fields.Add(new("Blocks", $"{blockErrors} failed their CRC-9"));
        }

        var pad = h.Format is 2 or 3 ? Math.Min(h.PadOctets, body.Length) : 0;
        var data = body[..^pad];
        a.Raw.Add("Data " + Convert.ToHexString(data));
        if (a.CrcOk != true)
        {
            a.Fields.Add(new("CRC", "failed"));
            output.Add(a);
            return;
        }

        if (h.Format == 0x0D)
        {
            a.Type = "Short data";
            a.Text = DmrText.DefinedData(h.DefinedDataFormat, data);
        }
        else if (h.Format == 0x0E)
        {
            a.Type = "Short data";
        }
        else if (h.Sap == 4)
        {
            Ip(a, data);
        }

        if (a.Text is { Length: > 0 } text)
        {
            a.Fields.Add(new("Text", text));
        }

        a.Fields.Add(new("Length", data.Length.ToString(CultureInfo.InvariantCulture) + " octets"));
        output.Add(a);
    }

    /// <summary>UDT appended blocks (TS 102 361-4 annex B.3): 96 bits each, the last ending in a CRC-CCITT over all of them.</summary>
    private static void Udt(DataTransfer d, DmrActivity a)
    {
        var bits = d.Blocks.SelectMany(x => x.Bits).ToArray();
        var payload = bits[..^16];
        a.CrcOk = DmrFec.CrcCcitt(payload) == DmrBits.Value(bits.AsSpan(bits.Length - 16, 16));
        var pad = Math.Min(d.Header.UdtPadNibbles * 4, payload.Length);
        payload = payload[..^pad];
        a.Raw.Add("UDT " + Convert.ToHexString(DmrBits.ToBytes(payload[..(payload.Length / 8 * 8)])));
        a.Type = "UDT " + DmrText.UdtFormatName(d.Header.UdtFormat);
        if (a.CrcOk != true)
        {
            a.Fields.Add(new("CRC", "failed"));
            return;
        }

        a.Text = DmrText.Udt(d.Header.UdtFormat, payload);
        if (a.Text is { Length: > 0 } t)
        {
            a.Fields.Add(new("Text", t));
        }
    }

    /// <summary>IPv4 and UDP headers; the text of a text message (UDP port 5016, TS 102 361-3 clause 5.7.1) as UTF-16.</summary>
    private static void Ip(DmrActivity a, byte[] data)
    {
        a.Type = "IP data";
        if (data.Length < 20 || data[0] >> 4 != 4)
        {
            return;
        }

        var ihl = (data[0] & 0x0F) * 4;
        var total = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2)), data.Length);
        var protocol = data[9];
        var src = new IPAddress(data.AsSpan(12, 4));
        var dst = new IPAddress(data.AsSpan(16, 4));
        a.Fields.Add(new("IP", $"{src} → {dst}, protocol {protocol}"));
        if (protocol != 17 || total < ihl + 8)
        {
            return;
        }

        var sport = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ihl));
        var dport = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ihl + 2));
        a.Fields.Add(new("UDP", $"port {sport} → {dport}"));
        var payload = data.AsSpan((ihl + 8)..total);
        if (dport != 5016 && sport != 5016)
        {
            return;
        }

        a.Type = "Text message";

        // The text follows a short header: take the first UTF-16 reading that is all text, else the longest mostly text.
        string? best = null;
        for (var skip = 0; skip <= Math.Min(12, payload.Length) && best is null; skip += 2)
        {
            foreach (var enc in new Encoding[] { Encoding.BigEndianUnicode, Encoding.Unicode })
            {
                var t = DmrText.Printable(enc.GetString(payload[skip..]));
                if (t.Length > 0 && !t.Contains('·') && DmrText.LooksLikeText(t))
                {
                    best = t;
                    break;
                }
            }
        }

        for (var skip = 0; skip <= Math.Min(12, payload.Length) && best is null; skip += 2)
        {
            var t = DmrText.Printable(Encoding.BigEndianUnicode.GetString(payload[skip..]));
            if (DmrText.LooksLikeText(t))
            {
                best = t;
            }
        }

        a.Text = best;
    }
}
