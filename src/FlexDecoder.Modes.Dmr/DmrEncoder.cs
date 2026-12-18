using System.Text;

namespace FlexDecoder.Modes.Dmr;

/// <summary>
/// Builds DMR bursts and modulates them, for tests and test recordings: a repeater's outbound
/// stream (both slots, CACH with TC and short LC, idle bursts where a slot has nothing to send) or
/// a direct mode transmission on one slot. Voice bursts carry random bits in place of AMBE+2
/// frames: no voice is ever encoded.
/// </summary>
public static class DmrEncoder
{
    // ---- Bursts ----

    /// <summary>A general data burst: 196 info bits, slot type for the colour code and data type, and a SYNC.</summary>
    public static byte[] DataBurst(DmrDataType type, int colourCode, ReadOnlySpan<byte> info196, DmrSyncKind sync)
    {
        var b = new byte[264];
        info196[..98].CopyTo(b);
        info196.Slice(98, 98).CopyTo(b.AsSpan(166));
        var st = DmrFec.Golay2008.Encode((colourCode << 4) | (int)type);
        DmrBits.Put(b.AsSpan(98, 10), st >> 10);
        DmrBits.Put(b.AsSpan(156, 10), st & 0x3FF);
        DmrBits.FromHex(Dmr.SyncHex[sync]).CopyTo(b, 108);
        return b;
    }

    /// <summary>A BPTC(196,96) data burst from 96 bits.</summary>
    public static byte[] BptcBurst(DmrDataType type, int colourCode, ReadOnlySpan<byte> bits96, DmrSyncKind sync)
    {
        var info = new byte[196];
        DmrFec.EncodeBptc19696(bits96, info);
        return DataBurst(type, colourCode, info, sync);
    }

    /// <summary>96 bits: ten octets and their CRC-CCITT with a data type mask.</summary>
    public static byte[] WithCrc(ReadOnlySpan<byte> octets10, int mask)
    {
        var bits = new byte[96];
        DmrBits.FromBytes(octets10).CopyTo(bits, 0);
        DmrBits.Put(bits.AsSpan(80, 16), DmrFec.CrcCcitt(bits.AsSpan(0, 80)) ^ mask);
        return bits;
    }

    /// <summary>96 bits: a full LC and its Reed-Solomon parity with the voice header or terminator mask.</summary>
    public static byte[] FullLc(ReadOnlySpan<byte> lc9, bool terminator)
    {
        var cw = new byte[12];
        lc9.CopyTo(cw);
        var parity = DmrFec.ReedSolomonParity(lc9);
        for (var i = 0; i < 3; i++)
        {
            cw[9 + i] = (byte)(parity[i] ^ (terminator ? 0x99 : 0x96));
        }

        return DmrBits.FromBytes(cw);
    }

    /// <summary>Nine LC octets of a group or unit to unit voice call.</summary>
    public static byte[] VoiceLc(bool group, int destination, int source, int options = 0) =>
    [
        (byte)(group ? 0 : 3), 0, (byte)options,
        (byte)(destination >> 16), (byte)(destination >> 8), (byte)destination,
        (byte)(source >> 16), (byte)(source >> 8), (byte)source,
    ];

    /// <summary>Talker alias header and blocks (FLCO 4 to 7) for 8-bit text.</summary>
    public static List<byte[]> TalkerAliasLcs(string alias)
    {
        var text = Encoding.Latin1.GetBytes(alias);
        var bits = new List<byte> { 0 };
        bits.AddRange(DmrBits.FromBytes(text));
        var lcs = new List<byte[]>();
        var header = new byte[72];
        DmrBits.Put(header.AsSpan(2, 6), 4);
        DmrBits.Put(header.AsSpan(16, 2), 1);
        DmrBits.Put(header.AsSpan(18, 5), text.Length);
        var k = 0;
        for (var i = 23; i < 72 && k < bits.Count; i++)
        {
            header[i] = bits[k++];
        }

        lcs.Add(DmrBits.ToBytes(header));
        for (var block = 5; block <= 7 && k < bits.Count; block++)
        {
            var b = new byte[72];
            DmrBits.Put(b.AsSpan(2, 6), block);
            for (var i = 16; i < 72 && k < bits.Count; i++)
            {
                b[i] = bits[k++];
            }

            lcs.Add(DmrBits.ToBytes(b));
        }

        return lcs;
    }

    /// <summary>A GPS info LC (FLCO 8).</summary>
    public static byte[] GpsLc(double latitude, double longitude)
    {
        var b = new byte[72];
        DmrBits.Put(b.AsSpan(2, 6), 8);
        DmrBits.Put(b.AsSpan(23, 25), (long)Math.Round(longitude * (1 << 25) / 360.0) & 0x1FFFFFF);
        DmrBits.Put(b.AsSpan(48, 24), (long)Math.Round(latitude * (1 << 24) / 180.0) & 0xFFFFFF);
        return DmrBits.ToBytes(b);
    }

    /// <summary>
    /// The six bursts (A to F) of a voice superframe: A with the voice SYNC, B to E with the
    /// embedded LC (when given), F with null embedded signalling; random bits for the voice.
    /// </summary>
    public static List<byte[]> Superframe(int colourCode, byte[]? embeddedLc9, DmrSyncKind voiceSync, Random random, bool privacy = false)
    {
        var embedded = new byte[128];
        if (embeddedLc9 is not null)
        {
            DmrFec.EncodeEmbeddedLc(DmrBits.FromBytes(embeddedLc9), embedded);
        }

        var bursts = new List<byte[]>();
        for (var k = 0; k < 6; k++)
        {
            var b = new byte[264];
            for (var i = 0; i < 264; i++)
            {
                b[i] = (byte)random.Next(2);
            }

            if (k == 0)
            {
                DmrBits.FromHex(Dmr.SyncHex[voiceSync]).CopyTo(b, 108);
            }
            else
            {
                var lcss = k switch { 1 => 1, 4 => 2, 5 => 0, _ => 3 };
                if (embeddedLc9 is null || k == 5)
                {
                    lcss = 0;
                }

                var emb = DmrFec.Qr1676.Encode((colourCode << 3) | ((privacy ? 1 : 0) << 2) | lcss);
                DmrBits.Put(b.AsSpan(108, 8), emb >> 8);
                DmrBits.Put(b.AsSpan(148, 8), emb & 0xFF);
                if (k <= 4 && embeddedLc9 is not null)
                {
                    embedded.AsSpan((k - 1) * 32, 32).CopyTo(b.AsSpan(116));
                }
                else
                {
                    b.AsSpan(116, 32).Clear();
                }
            }

            bursts.Add(b);
        }

        return bursts;
    }

    /// <summary>A whole voice call on one slot: two voice LC headers, superframes, two terminators.</summary>
    public static List<byte[]> VoiceCall(
        int colourCode, bool group, int destination, int source, int superframes, Random random,
        int options = 0, string? talkerAlias = null, (double Lat, double Lon)? gps = null, bool bs = true, bool piHeader = false, DmrSyncKind? directSync = null)
    {
        var dataSync = directSync ?? (bs ? DmrSyncKind.BsData : DmrSyncKind.MsData);
        var voiceSync = directSync switch
        {
            DmrSyncKind.Ts1Data => DmrSyncKind.Ts1Voice,
            DmrSyncKind.Ts2Data => DmrSyncKind.Ts2Voice,
            _ => bs ? DmrSyncKind.BsVoice : DmrSyncKind.MsVoice,
        };
        var lc = VoiceLc(group, destination, source, options);
        var bursts = new List<byte[]>
        {
            BptcBurst(DmrDataType.VoiceLcHeader, colourCode, FullLc(lc, false), dataSync),
            BptcBurst(DmrDataType.VoiceLcHeader, colourCode, FullLc(lc, false), dataSync),
        };
        if (piHeader)
        {
            // A PI header with made-up algorithm and key fields: only its presence is ever read.
            bursts.Add(BptcBurst(DmrDataType.PiHeader, colourCode, WithCrc([0x21, 0x01, 0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0, 0], DmrFec.MaskPiHeader), dataSync));
        }

        // Embedded LCs in turn: the call's LC, then talker alias and GPS when given.
        var embedded = new List<byte[]> { lc };
        if (talkerAlias is not null)
        {
            embedded.AddRange(TalkerAliasLcs(talkerAlias));
        }

        if (gps is { } g)
        {
            embedded.Add(GpsLc(g.Lat, g.Lon));
        }

        var privacy = (options & 0x40) != 0;
        for (var s = 0; s < superframes; s++)
        {
            bursts.AddRange(Superframe(colourCode, embedded[s % embedded.Count], voiceSync, random, privacy));
        }

        bursts.Add(BptcBurst(DmrDataType.TerminatorWithLc, colourCode, FullLc(lc, true), dataSync));
        bursts.Add(BptcBurst(DmrDataType.TerminatorWithLc, colourCode, FullLc(lc, true), dataSync));
        return bursts;
    }

    public static byte[] CsbkBurst(int colourCode, ReadOnlySpan<byte> octets10, DmrSyncKind sync = DmrSyncKind.BsData) =>
        BptcBurst(DmrDataType.Csbk, colourCode, WithCrc(octets10, DmrFec.MaskCsbk), sync);

    /// <summary>An MBC: header (LB cleared) and one last block carrying 79 data bits.</summary>
    public static List<byte[]> MbcBursts(int colourCode, byte[] headerOctets10, byte[] lastBlock79, DmrSyncKind sync = DmrSyncKind.BsData)
    {
        var header = (byte[])headerOctets10.Clone();
        header[0] &= 0x7F;
        var last = new byte[96];
        last[0] = 1;
        lastBlock79.CopyTo(last, 1);
        DmrBits.Put(last.AsSpan(80, 16), DmrFec.CrcCcitt(last.AsSpan(0, 80)));
        return
        [
            BptcBurst(DmrDataType.MbcHeader, colourCode, WithCrc(header, DmrFec.MaskMbcHeader), sync),
            BptcBurst(DmrDataType.MbcContinuation, colourCode, last, sync),
        ];
    }

    /// <summary>
    /// Defined short data (DD_HEAD, TS 102 361-1 clause 9.2.11) with rate ½ unconfirmed blocks;
    /// the text in ISO 8859-1 (format 3) or UTF-16BE (format 0x14).
    /// </summary>
    public static List<byte[]> ShortData(int colourCode, bool group, int destination, int source, string text, int ddFormat = 3, DmrSyncKind sync = DmrSyncKind.BsData)
    {
        var payload = ddFormat == 0x14 ? Encoding.BigEndianUnicode.GetBytes(text) : Encoding.Latin1.GetBytes(text);
        var blocks = (payload.Length + 4 + 11) / 12;
        var body = new byte[(blocks * 12) - 4];
        payload.CopyTo(body, 0);
        var header = new byte[10];
        header[0] = (byte)((group ? 0x80 : 0) | (((blocks >> 4) & 3) << 4) | 0x0D);
        header[1] = (byte)((10 << 4) | (blocks & 0x0F));
        Address(header, 2, destination);
        Address(header, 5, source);
        header[8] = (byte)(ddFormat << 2);
        header[9] = (byte)((body.Length - payload.Length) * 8);
        return Packet(colourCode, header, body, sync);
    }

    /// <summary>An unconfirmed IPv4/UDP text message to port 5016 (TS 102 361-3), UTF-16BE after a two-octet header.</summary>
    public static List<byte[]> IpText(int colourCode, int destination, int source, string text, DmrSyncKind sync = DmrSyncKind.BsData)
    {
        var message = new List<byte> { 0x00, 0x00 };
        message.AddRange(Encoding.BigEndianUnicode.GetBytes(text));
        var udp = new byte[8 + message.Count];
        udp[0] = 0x13;
        udp[1] = 0x98;
        udp[2] = 0x13;
        udp[3] = 0x98;
        udp[4] = (byte)(udp.Length >> 8);
        udp[5] = (byte)udp.Length;
        message.CopyTo(udp, 8);
        var ip = new byte[20 + udp.Length];
        ip[0] = 0x45;
        ip[2] = (byte)(ip.Length >> 8);
        ip[3] = (byte)ip.Length;
        ip[8] = 64;
        ip[9] = 17;
        byte[] src = [12, (byte)(source >> 16), (byte)(source >> 8), (byte)source];
        byte[] dst = [12, (byte)(destination >> 16), (byte)(destination >> 8), (byte)destination];
        src.CopyTo(ip, 12);
        dst.CopyTo(ip, 16);
        udp.CopyTo(ip, 20);

        var blocks = (ip.Length + 4 + 11) / 12;
        var body = new byte[(blocks * 12) - 4];
        ip.CopyTo(body, 0);
        var pad = body.Length - ip.Length;
        var header = new byte[10];
        header[0] = (byte)(0x02 | ((pad & 0x10) != 0 ? 0x10 : 0));
        header[1] = (byte)((4 << 4) | (pad & 0x0F));
        Address(header, 2, destination);
        Address(header, 5, source);
        header[8] = (byte)(0x80 | blocks);
        return Packet(colourCode, header, body, sync);
    }

    /// <summary>A UDT header and its rate ½ appended blocks (TS 102 361-4 annex B.3), ISO 7-bit text (format 3).</summary>
    public static List<byte[]> UdtText(int colourCode, int destination, int source, string text, DmrSyncKind sync = DmrSyncKind.BsData)
    {
        var bits = new List<byte>();
        foreach (var c in text)
        {
            var b = new byte[7];
            DmrBits.Put(b, c & 0x7F);
            bits.AddRange(b);
        }

        var blocks = Math.Clamp((bits.Count + 16 + 95) / 96, 1, 4);
        var total = (blocks * 96) - 16;
        var padNibbles = (total - bits.Count) / 4;
        while (bits.Count < total)
        {
            bits.Add(0);
        }

        var crc = DmrFec.CrcCcitt(bits.ToArray());
        var crcBits = new byte[16];
        DmrBits.Put(crcBits, crc);
        bits.AddRange(crcBits);
        var header = new byte[10];
        header[0] = 0x00;
        header[1] = 3;
        Address(header, 2, destination);
        Address(header, 5, source);
        header[8] = (byte)((padNibbles << 3) | (blocks - 1));
        header[9] = 0;
        var bursts = new List<byte[]> { BptcBurst(DmrDataType.DataHeader, colourCode, WithCrc(header, DmrFec.MaskDataHeader), sync) };
        for (var k = 0; k < blocks; k++)
        {
            bursts.Add(BptcBurst(DmrDataType.Rate12Data, colourCode, bits.GetRange(k * 96, 96).ToArray(), sync));
        }

        return bursts;
    }

    private static List<byte[]> Packet(int colourCode, byte[] header, byte[] body, DmrSyncKind sync)
    {
        var crc = DmrFec.Crc32(body);
        var all = new byte[body.Length + 4];
        body.CopyTo(all, 0);
        all[^4] = (byte)crc;
        all[^3] = (byte)(crc >> 8);
        all[^2] = (byte)(crc >> 16);
        all[^1] = (byte)(crc >> 24);
        var bursts = new List<byte[]> { BptcBurst(DmrDataType.DataHeader, colourCode, WithCrc(header, DmrFec.MaskDataHeader), sync) };
        for (var k = 0; k < all.Length / 12; k++)
        {
            bursts.Add(BptcBurst(DmrDataType.Rate12Data, colourCode, DmrBits.FromBytes(all.AsSpan(k * 12, 12)), sync));
        }

        return bursts;
    }

    private static void Address(byte[] o, int at, int id)
    {
        o[at] = (byte)(id >> 16);
        o[at + 1] = (byte)(id >> 8);
        o[at + 2] = (byte)id;
    }

    public static byte[] IdleBurst(int colourCode) =>
        BptcBurst(DmrDataType.Idle, colourCode, new byte[96], DmrSyncKind.BsData);

    /// <summary>A CACH: TACT (AT, TC, LCSS with Hamming 7,4) and 17 payload bits, interleaved.</summary>
    public static byte[] Cach(int tc, int lcss, ReadOnlySpan<byte> payload17, bool busy = true)
    {
        var tact = DmrFec.Hamming743.Encode(((busy ? 1 : 0) << 3) | (tc << 2) | lcss);
        int[] tactAt = [0, 4, 8, 12, 14, 18, 22];
        int[] payloadAt = [1, 2, 3, 5, 6, 7, 9, 10, 11, 13, 15, 16, 17, 19, 20, 21, 23];
        var c = new byte[24];
        for (var i = 0; i < 7; i++)
        {
            c[tactAt[i]] = (byte)((tact >> (6 - i)) & 1);
        }

        for (var i = 0; i < 17; i++)
        {
            c[payloadAt[i]] = payload17[i];
        }

        return c;
    }

    /// <summary>A C_SYS_Parms short LC (28 bits) for a system code's 14 bits.</summary>
    public static byte[] SystemParmsShortLc(int sysCode14, bool controlChannel = true)
    {
        var s = new byte[28];
        DmrBits.Put(s.AsSpan(0, 4), controlChannel ? 2 : 3);
        DmrBits.Put(s.AsSpan(4, 14), sysCode14);
        return s;
    }

    /// <summary>
    /// A repeater's outbound stream: slot 1 and 2 bursts alternate, each after a CACH carrying the
    /// short LC (repeated) when given; a slot with nothing more to send sends idle bursts.
    /// Returns the 144-symbol slots in order.
    /// </summary>
    public static List<int> RepeaterSymbols(IReadOnlyList<byte[]> slot1, IReadOnlyList<byte[]> slot2, int colourCode, byte[]? shortLc28 = null, int minimumSlots = 0)
    {
        var count = Math.Max(Math.Max(slot1.Count, slot2.Count) * 2, minimumSlots);
        var slc = new byte[68];
        if (shortLc28 is not null)
        {
            DmrFec.EncodeShortLc(shortLc28, slc);
        }

        var symbols = new List<int>(count * Dmr.SlotSymbols);
        var idle = IdleBurst(colourCode);
        for (var i = 0; i < count; i++)
        {
            var tc = i & 1;
            var list = tc == 0 ? slot1 : slot2;
            var burst = i / 2 < list.Count ? list[i / 2] : idle;
            var fragment = i % 4;
            var lcss = shortLc28 is null ? 0 : fragment switch { 0 => 1, 3 => 2, _ => 3 };
            var payload = shortLc28 is null ? new byte[17] : slc.AsSpan(fragment * 17, 17).ToArray();
            AddBits(symbols, Cach(tc, lcss, payload));
            AddBits(symbols, burst);
        }

        return symbols;
    }

    /// <summary>
    /// A direct mode or radio transmission on one slot: each burst after 12 symbols of silence
    /// (null in the result: the carrier is off), the other slot silent.
    /// </summary>
    public static List<int?> SingleSlotSymbols(IReadOnlyList<byte[]> bursts)
    {
        var symbols = new List<int?>();
        foreach (var b in bursts)
        {
            for (var i = 0; i < Dmr.CachSymbols; i++)
            {
                symbols.Add(null);
            }

            foreach (var s in ToSymbols(b))
            {
                symbols.Add(s);
            }

            for (var i = 0; i < Dmr.SlotSymbols; i++)
            {
                symbols.Add(null);
            }
        }

        return symbols;
    }

    private static void AddBits(List<int> symbols, ReadOnlySpan<byte> bits)
    {
        for (var i = 0; i + 1 < bits.Length; i += 2)
        {
            symbols.Add(Dmr.SymbolOf((bits[i] << 1) | bits[i + 1]));
        }
    }

    public static int[] ToSymbols(ReadOnlySpan<byte> bits)
    {
        var s = new List<int>(bits.Length / 2);
        AddBits(s, bits);
        return [.. s];
    }

    /// <summary>
    /// 4FSK: root raised cosine shaped symbols (roll-off 0.2) on FM, ±1 944 Hz for ±3, as
    /// interleaved I/Q at <paramref name="sampleRate"/> (a whole multiple of 4 800). Null symbols
    /// are carrier off.
    /// </summary>
    public static float[] Modulate(IReadOnlyList<int?> symbols, double sampleRate, double carrierOffsetHz = 0)
    {
        var sps = (int)Math.Round(sampleRate / Dmr.SymbolRate);
        if (Math.Abs((sps * Dmr.SymbolRate) - sampleRate) > 1e-6)
        {
            throw new ArgumentException("The sample rate must be a whole multiple of 4 800 Hz.", nameof(sampleRate));
        }

        var rrc = DmrDemodulator.RootRaisedCosine(sps, Dmr.RollOff, 6);
        var half = rrc.Length / 2;
        var n = (symbols.Count * sps) + rrc.Length;
        var freq = new double[n];
        var on = new double[n];
        for (var k = 0; k < symbols.Count; k++)
        {
            for (var j = 0; j < sps; j++)
            {
                on[(k * sps) + j + half] = symbols[k] is null ? 0 : 1;
            }

            if (symbols[k] is not { } s)
            {
                continue;
            }

            var amplitude = s * Dmr.OuterDeviationHz / 3 * sps;
            for (var t = 0; t < rrc.Length; t++)
            {
                freq[(k * sps) + t] += amplitude * rrc[t];
            }
        }

        var iq = new float[2 * n];
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            phase += 2 * Math.PI * (freq[i] + carrierOffsetHz) / sampleRate;
            iq[2 * i] = (float)(on[i] * Math.Cos(phase));
            iq[(2 * i) + 1] = (float)(on[i] * Math.Sin(phase));
        }

        return iq;
    }

    public static float[] Modulate(IReadOnlyList<int> symbols, double sampleRate, double carrierOffsetHz = 0) =>
        Modulate([.. symbols.Select(s => (int?)s)], sampleRate, carrierOffsetHz);
}
