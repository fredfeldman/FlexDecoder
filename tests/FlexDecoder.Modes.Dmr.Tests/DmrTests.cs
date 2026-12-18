using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Trunking;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Dmr.Tests;

public sealed class DmrTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth.</summary>
    private const double NoiseBandwidthHz = 12_500;

    private const double TsccHz = 453_100_000;
    private const double TrafficHz = 453_150_000;

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    // ---- Signal helpers ----

    private static float[] Air(IReadOnlyList<int?> symbols, double? snrDb = null, int seed = 1, double carrierHz = 0)
    {
        var gap = new float[(int)(0.2 * Rate) * 2];
        var iq = new List<float>(gap);
        iq.AddRange(DmrEncoder.Modulate(symbols, Rate, carrierHz));
        iq.AddRange(gap);
        var result = iq.ToArray();
        AddNoise(result, snrDb ?? 40, seed);
        return result;
    }

    private static float[] Air(IReadOnlyList<int> symbols, double? snrDb = null, int seed = 1, double carrierHz = 0) =>
        Air([.. symbols.Select(s => (int?)s)], snrDb, seed, carrierHz);

    private static void AddNoise(float[] iq, double snrDb, int seed)
    {
        var random = new Random(seed);
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) * Rate / NoiseBandwidthHz / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(sigma * Gaussian(random));
        }
    }

    private static double Gaussian(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    private static List<DmrActivity> Receive(float[] iq)
    {
        var receiver = new DmrReceiver(Rate);
        var found = new List<DmrActivity>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), found);
        }

        receiver.Flush(found);
        return found;
    }

    private static List<DecodedMessage> Decode(float[] iq, DmrDecoderMode mode, double frequencyHz = TsccHz, DateTimeOffset? start = null)
    {
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(frequencyHz, Rate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                messages.Add(m);
            }
        });
        using var decoder = mode.CreateDecoder(context);
        for (var i = 0; i < iq.Length; i += 4800)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(4800, iq.Length - i)), start ?? Start);
        }

        decoder.Flush();
        return messages;
    }

    private static string Field(DecodedMessage m, string key) => m.Fields.FirstOrDefault(f => f.Key == key).Value;

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    private sealed class Frequencies(params double[] dmr) : IFrequencyDatabase
    {
        public IReadOnlyList<KnownFrequency> All { get; } = [.. dmr.Select(f => new KnownFrequency(f, DmrDecoderMode.ModeId, "DMR", ModeCategory.Utility, 0, 12_500))];

        public IReadOnlyList<KnownFrequency> Between(double lowHz, double highHz) => [.. All.Where(f => f.FrequencyHz >= lowHz && f.FrequencyHz <= highHz)];

        public void AddBookmark(KnownFrequency bookmark)
        {
        }

        public bool RemoveBookmark(KnownFrequency bookmark) => false;

        public bool Learn(KnownFrequency frequency) => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    // ---- FEC ----

    [Fact]
    public void Bptc_corrects_scattered_errors()
    {
        var random = new Random(3);
        var data = new byte[96];
        for (var i = 0; i < 96; i++)
        {
            data[i] = (byte)random.Next(2);
        }

        var tx = new byte[196];
        DmrFec.EncodeBptc19696(data, tx);
        Assert.Equal(0, tx[0]);
        foreach (var i in new[] { 5, 60, 111, 170 })
        {
            tx[i] ^= 1;
        }

        var rx = new byte[96];
        Assert.True(DmrFec.DecodeBptc19696(tx, rx, out var corrected));
        Assert.Equal(data, rx);
        Assert.True(corrected >= 4);
    }

    [Fact]
    public void Golay_qr_and_hamming_codes_correct_their_errors()
    {
        var golay = DmrFec.Golay2008.Encode(0xA7);
        var g = golay ^ 0b1000_0000_0100_0000_0010;
        Assert.True(DmrFec.Golay2008.TryCorrect(ref g, out var ge));
        Assert.Equal(golay, g);
        Assert.Equal(3, ge);

        var qr = DmrFec.Qr1676.Encode(0x55);
        var q = qr ^ 0b0100_0000_0000_0010;
        Assert.True(DmrFec.Qr1676.TryCorrect(ref q, out _));
        Assert.Equal(qr, q);

        var tact = DmrFec.Hamming743.Encode(0b1011);
        var t = tact ^ 0b0010000;
        Assert.True(DmrFec.Hamming743.TryCorrect(ref t, out _));
        Assert.Equal(tact, t);
    }

    [Fact]
    public void Reed_solomon_corrects_one_octet()
    {
        byte[] lc = [0x00, 0x00, 0x20, 0x00, 0x00, 0x09, 0x23, 0x45, 0x67];
        var cw = new byte[12];
        lc.CopyTo(cw, 0);
        DmrFec.ReedSolomonParity(lc).CopyTo(cw, 9);
        Assert.Equal(0, DmrFec.ReedSolomonCheck(cw));
        cw[4] ^= 0x5A;
        Assert.Equal(1, DmrFec.ReedSolomonCheck(cw));
        Assert.Equal(lc, cw[..9]);
        cw[1] ^= 0x11;
        cw[7] ^= 0x22;
        Assert.Equal(-1, DmrFec.ReedSolomonCheck(cw));
    }

    [Fact]
    public void Embedded_and_short_lc_round_trip()
    {
        var lc = DmrBits.FromBytes(DmrEncoder.VoiceLc(true, 91, 2_345_678, 0x80));
        var emb = new byte[128];
        DmrFec.EncodeEmbeddedLc(lc, emb);
        emb[17] ^= 1;
        var back = new byte[72];
        Assert.True(DmrFec.DecodeEmbeddedLc(emb, back));
        Assert.Equal(lc, back);

        var slc = DmrEncoder.SystemParmsShortLc(0b01_0000101_00011);
        var tx = new byte[68];
        DmrFec.EncodeShortLc(slc, tx);
        tx[30] ^= 1;
        var got = new byte[28];
        Assert.True(DmrFec.DecodeShortLc(tx, got));
        Assert.Equal(slc, got);
    }

    [Fact]
    public void Trellis_decodes_noisy_symbols()
    {
        var random = new Random(9);
        var bits = new byte[144];
        for (var i = 0; i < 144; i++)
        {
            bits[i] = (byte)random.Next(2);
        }

        var symbols = DmrFec.EncodeTrellis34(bits).Select(s => s + (0.6 * Gaussian(random))).ToArray();
        var back = new byte[144];
        DmrFec.DecodeTrellis34(symbols, back);
        Assert.Equal(bits, back);
    }

    [Fact]
    public void Crc_32_checks_data_and_crc_9_the_block()
    {
        byte[] data = [0x45, 0x00, 0x00, 0x1C, 0x12, 0x34];
        var crc = DmrFec.Crc32(data);
        Assert.NotEqual(crc, DmrFec.Crc32([0x45, 0x00, 0x00, 0x1C, 0x12, 0x35]));
        var block = DmrBits.FromBytes(data);
        Assert.NotEqual(DmrFec.Crc9(block, 1), DmrFec.Crc9(block, 2));
    }

    [Fact]
    public void Voice_and_data_syncs_are_complements()
    {
        foreach (var (voice, data) in new[] { (DmrSyncKind.BsVoice, DmrSyncKind.BsData), (DmrSyncKind.MsVoice, DmrSyncKind.MsData), (DmrSyncKind.Ts1Voice, DmrSyncKind.Ts1Data), (DmrSyncKind.Ts2Voice, DmrSyncKind.Ts2Data) })
        {
            var v = Dmr.SyncSymbols(voice);
            var d = Dmr.SyncSymbols(data);
            Assert.All(v, s => Assert.Equal(3, Math.Abs(s)));
            Assert.Equal(v.Select(s => -s), d);
        }
    }

    [Fact]
    public void Talker_alias_and_gps_lcs_are_read()
    {
        var alias = new DmrTalkerAlias();
        foreach (var lc in DmrEncoder.TalkerAliasLcs("Unit 7 Fire"))
        {
            alias.Add(new DmrLc(lc));
        }

        Assert.Equal("Unit 7 Fire", alias.Text);

        var gps = new DmrLc(DmrEncoder.GpsLc(-41.2865, 174.7762)).Gps;
        Assert.NotNull(gps);
        Assert.Equal(-41.2865, gps.Value.Latitude, 4);
        Assert.Equal(174.7762, gps.Value.Longitude, 4);
    }

    // ---- Calls and data on the air ----

    [Fact]
    public void Repeater_group_call_with_alias_and_position()
    {
        var random = new Random(1);
        var call = DmrEncoder.VoiceCall(5, group: true, destination: 91, source: 2_345_678, superframes: 12, random, options: 0x02, talkerAlias: "Unit 7 Fire", gps: (-41.2865, 174.7762));
        var symbols = DmrEncoder.RepeaterSymbols(call, [], 5, minimumSlots: (call.Count * 2) + 20);
        var calls = Receive(Air(symbols, snrDb: 25)).Where(a => a.Kind == DmrActivityKind.VoiceCall).ToList();
        var c = Assert.Single(calls);
        Assert.Equal(1, c.Slot);
        Assert.Equal(5, c.ColourCode);
        Assert.Equal(2_345_678, c.Source);
        Assert.Equal(91, c.Destination);
        Assert.True(c.Group);
        Assert.Equal(2, c.Priority);
        Assert.False(c.Emergency);
        Assert.False(c.Privacy);
        Assert.False(c.LateEntry);
        Assert.True(c.Terminated);
        Assert.True(c.FromBaseStation);
        Assert.Equal("Unit 7 Fire", c.TalkerAlias);
        Assert.NotNull(c.Position);
        Assert.InRange(c.Position.Value.Latitude, -41.2875, -41.2855);
        var seconds = (c.EndSample - c.StartSample) / Rate;
        output.WriteLine($"call {seconds:0.00} s");
        Assert.InRange(seconds, (call.Count - 1) * 0.06 * 0.95, call.Count * 0.06 * 1.05);
    }

    [Fact]
    public void Private_emergency_encrypted_call_on_slot_2_with_a_call_on_slot_1()
    {
        var random = new Random(2);
        var group = DmrEncoder.VoiceCall(3, true, 100, 1001, 8, random);
        var priv = DmrEncoder.VoiceCall(3, false, 2002, 3003, 8, random, options: 0x80 | 0x40, piHeader: true);
        var symbols = DmrEncoder.RepeaterSymbols(group, priv, 3, minimumSlots: 200);
        var calls = Receive(Air(symbols, snrDb: 25, carrierHz: 700)).Where(a => a.Kind == DmrActivityKind.VoiceCall).OrderBy(a => a.Slot).ToList();

        Assert.Equal(2, calls.Count);
        Assert.Equal(1, calls[0].Slot);
        Assert.Equal(100, calls[0].Destination);
        Assert.False(calls[0].Privacy);
        Assert.Equal(2, calls[1].Slot);
        Assert.False(calls[1].Group);
        Assert.Equal(2002, calls[1].Destination);
        Assert.Equal(3003, calls[1].Source);
        Assert.True(calls[1].Emergency);
        Assert.True(calls[1].Privacy);
    }

    [Fact]
    public void Late_entry_takes_the_ids_from_the_embedded_lc()
    {
        var random = new Random(4);
        var call = DmrEncoder.VoiceCall(1, true, 9, 777, 6, random);

        // Drop the two voice headers and the terminators: the call is joined late and the signal stops.
        var middle = call.Skip(2).Take(call.Count - 4).ToList();
        var symbols = DmrEncoder.RepeaterSymbols(middle, [], 1);
        var c = Assert.Single(Receive(Air(symbols, snrDb: 25)), a => a.Kind == DmrActivityKind.VoiceCall);
        Assert.True(c.LateEntry);
        Assert.False(c.Terminated);
        Assert.Equal(777, c.Source);
        Assert.Equal(9, c.Destination);
    }

    [Fact]
    public void Direct_mode_call_names_its_slot()
    {
        var random = new Random(5);
        var call = DmrEncoder.VoiceCall(2, true, 1, 4242, 4, random, directSync: DmrSyncKind.Ts2Data);
        var c = Assert.Single(Receive(Air(DmrEncoder.SingleSlotSymbols(call), snrDb: 25)), a => a.Kind == DmrActivityKind.VoiceCall);
        Assert.Equal(2, c.Slot);
        Assert.Equal(4242, c.Source);
        Assert.False(c.FromBaseStation);
    }

    [Fact]
    public void Radio_sourced_call_is_read_without_a_cach()
    {
        var random = new Random(6);
        var call = DmrEncoder.VoiceCall(7, false, 55, 66, 4, random, bs: false);
        var c = Assert.Single(Receive(Air(DmrEncoder.SingleSlotSymbols(call), snrDb: 25)), a => a.Kind == DmrActivityKind.VoiceCall);
        Assert.Null(c.Slot);
        Assert.Equal(7, c.ColourCode);
        Assert.Equal(66, c.Source);
        Assert.Equal(55, c.Destination);
    }

    [Theory]
    [InlineData(3, "Meet at the north gate, 14:30. Ça va?")]
    [InlineData(0x14, "Status: all units clear — ✓")]
    public void Short_data_text(int format, string text)
    {
        var data = DmrEncoder.ShortData(4, false, 1234, 5678, text, format);
        var a = Assert.Single(Receive(Air(DmrEncoder.RepeaterSymbols(data, [], 4, minimumSlots: 60), snrDb: 25)), x => x.Kind == DmrActivityKind.Data);
        Assert.True(a.CrcOk);
        Assert.Equal(text, a.Text);
        Assert.Equal(5678, a.Source);
        Assert.Equal(1234, a.Destination);
        Assert.False(a.Group);
    }

    [Fact]
    public void Ip_text_message_and_udt_text()
    {
        var ip = DmrEncoder.IpText(1, 2001, 3001, "Return to base");
        var udt = DmrEncoder.UdtText(1, 2002, 3002, "HELLO TSCC");
        var found = Receive(Air(DmrEncoder.RepeaterSymbols(ip, udt, 1, minimumSlots: 80), snrDb: 25)).Where(x => x.Kind == DmrActivityKind.Data).ToList();

        var t = Assert.Single(found, x => x.Slot == 1);
        Assert.True(t.CrcOk);
        Assert.Equal("Text message", t.Type);
        Assert.Equal("Return to base", t.Text);
        var u = Assert.Single(found, x => x.Slot == 2);
        Assert.True(u.CrcOk);
        Assert.Equal("HELLO TSCC", u.Text);
        Assert.Equal(3002, u.Source);
    }

    [Fact]
    public void Short_lc_gives_the_system_and_csbks_are_reported_once()
    {
        var sys14 = (1 << 12) | (5 << 5) | 3; // Small model, network 5, site 3
        var aloha = Enumerable.Repeat(DmrEncoder.CsbkBurst(1, DmrTrunk.AlohaOctets((sys14 << 2) | 0)), 40).ToList();
        var found = Receive(Air(DmrEncoder.RepeaterSymbols(aloha, aloha, 1, DmrEncoder.SystemParmsShortLc(sys14)), snrDb: 25));

        var system = found.Where(a => a.Kind == DmrActivityKind.SystemInfo).ToList();
        Assert.NotEmpty(system);
        Assert.Single(system, s => !s.Repeat);
        Assert.Contains("Small network 5, site 3", system[0].ShortLc!.Describe());

        var csbks = found.Where(a => a.Kind == DmrActivityKind.Csbk).ToList();
        Assert.True(csbks.Count >= 70);
        Assert.Equal(2, csbks.Count(c => !c.Repeat));
        Assert.All(csbks, c => Assert.Equal("Aloha", c.Type));
    }

    [Fact]
    public void Auto_channels_are_off_until_switched_on()
    {
        var settings = new Settings();
        var mode = new DmrDecoderMode(settings, new Frequencies(TsccHz));
        Assert.Empty(mode.AutoChannelFrequencies);
        settings.Current.Dmr.Enabled = true;
        Assert.Equal([TsccHz], mode.AutoChannelFrequencies);
    }

    [Fact]
    public void Mode_message_has_the_call_fields()
    {
        var random = new Random(7);
        var call = DmrEncoder.VoiceCall(5, true, 91, 2_345_678, 4, random, options: 0x80, talkerAlias: "Ops");
        var messages = Decode(Air(DmrEncoder.RepeaterSymbols(call, [], 5, minimumSlots: 40), snrDb: 25), new DmrDecoderMode());
        var m = Assert.Single(messages, x => x.Fields.Any(f => f.Key == "Duration"));
        output.WriteLine(m.Summary);
        Assert.StartsWith("TS1 CC5 Group voice 2345678 → TG 91", m.Summary, StringComparison.Ordinal);
        Assert.Contains("EMERGENCY", m.Summary, StringComparison.Ordinal);
        Assert.Equal("Ops", Field(m, "Talker alias"));
        Assert.Equal("talkgroup 91", Field(m, "To"));
        Assert.NotNull(m.SnrDb);
    }

    // ---- Tier III trunking ----

    private static List<byte[]> ControlChannel(int sys16, params byte[][] extra)
    {
        var bursts = new List<byte[]>();
        for (var i = 0; i < 10; i++)
        {
            bursts.Add(DmrEncoder.CsbkBurst(1, DmrTrunk.AlohaOctets(sys16)));
        }

        foreach (var e in extra)
        {
            bursts.Add(e);
            bursts.Add(e);
            bursts.Add(DmrEncoder.CsbkBurst(1, DmrTrunk.AlohaOctets(sys16)));
        }

        return bursts;
    }

    [Fact]
    public void Grant_on_the_control_channel_opens_the_traffic_channel_from_the_plan()
    {
        var settings = new Settings();
        settings.Current.Dmr.Enabled = true;
        settings.Current.Dmr.ChannelPlan = "# test plan\n1 = 453.100\n2 = 453.150\n";
        var tracker = new TrunkTracker();
        var mode = new DmrDecoderMode(settings, new Frequencies(TsccHz), tracker);
        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => Interlocked.Increment(ref changed);
        var sys16 = ((1 << 12) | (5 << 5) | 3) << 2;

        var grant = DmrEncoder.CsbkBurst(1, DmrTrunk.GrantOctets(49, lpcn: 2, slot: 2, emergency: false, target: 91, source: 2_345_678));
        var tscc = Decode(Air(DmrEncoder.RepeaterSymbols(ControlChannel(sys16, grant), [], 1), snrDb: 25), mode, TsccHz);
        Assert.Contains(tscc, m => m.Summary.Contains("Talkgroup voice channel grant", StringComparison.Ordinal));

        var system = Assert.Single(tracker.Systems);
        Assert.Equal("Small-5", system.SystemId);
        Assert.Equal(TsccHz, system.ControlFrequencyHz);
        var call = Assert.Single(tracker.Calls);
        Assert.Equal(91, call.Target);
        Assert.True(call.Group);
        Assert.Equal(TrafficHz, call.FrequencyHz);
        Assert.Equal(2, call.Slot);
        Assert.Equal([TrafficHz], tracker.TrafficFrequencies);
        Assert.Contains(TrafficHz, mode.AutoChannelFrequencies);

        // The call on the traffic channel, a second later, is attributed to the system.
        var random = new Random(8);
        var voice = DmrEncoder.VoiceCall(1, true, 91, 2_345_678, 4, random, talkerAlias: "Ops");
        var traffic = Decode(Air(DmrEncoder.RepeaterSymbols([], voice, 1, minimumSlots: 60), snrDb: 25), mode, TrafficHz, Start + TimeSpan.FromSeconds(1));
        var m = Assert.Single(traffic, x => x.Fields.Any(f => f.Key == "Duration"));
        Assert.Equal("DMR Tier III Small-5", Field(m, "System"));
        var followed = Assert.Single(tracker.Calls);
        Assert.True(followed.Followed);
        Assert.Equal("Ops", followed.TalkerAlias);

        // Long after, the traffic channel is closed.
        tracker.Expire(Start + TimeSpan.FromMinutes(1));
        Assert.Empty(tracker.TrafficFrequencies);
        Assert.DoesNotContain(TrafficHz, mode.AutoChannelFrequencies);
        Assert.Equal(1, tracker.Talkgroups.Single().Calls);
        // Raised through the thread pool, which other tests can keep busy for seconds on a small CI runner.
        SpinWait.SpinUntil(() => Volatile.Read(ref changed) >= 2, 30_000);
        Assert.True(changed >= 2);
    }

    [Fact]
    public void Absolute_grant_and_channel_announcement_carry_their_frequencies()
    {
        var tracker = new TrunkTracker();
        var mode = new DmrDecoderMode(null, null, tracker);
        var sys16 = ((2 << 12) | (3 << 8) | 17) << 2;
        var grantHeader = DmrTrunk.GrantOctets(48, lpcn: 0xFFF, slot: 1, emergency: true, target: 4321, source: 1234);
        var mbc = DmrEncoder.MbcBursts(1, grantHeader, DmrTrunk.CdefBlock(48, 77, 458_600_000, 468_612_500, 1));

        var bursts = ControlChannel(sys16);
        bursts.AddRange(mbc);
        bursts.Add(DmrEncoder.CsbkBurst(1, DmrTrunk.AlohaOctets(sys16)));
        Decode(Air(DmrEncoder.RepeaterSymbols(bursts, [], 1), snrDb: 25), mode, TsccHz);

        var call = Assert.Single(tracker.Calls);
        Assert.False(call.Group);
        Assert.True(call.Emergency);
        Assert.Equal(468_612_500, call.FrequencyHz);
        Assert.Equal("LPCN 77 slot 1", call.Channel);
        Assert.Equal(468_612_500, mode.Plan.Lookup("Large-3", 77));
    }

    [Fact]
    public void Payload_channel_clear_closes_the_traffic_channel()
    {
        var tracker = new TrunkTracker();
        tracker.Grant(new TrunkGrant("DMR Tier III", "Small-5", 91, true, 1, "Voice", "LPCN 2 slot 1", TrafficHz, 1, false, false, Start));
        Assert.Equal([TrafficHz], tracker.TrafficFrequencies);
        var mode = new DmrDecoderMode(null, null, tracker);
        var clear = DmrEncoder.CsbkBurst(1, DmrTrunk.ClearOctets(2, true, 91, 1));
        Decode(Air(DmrEncoder.RepeaterSymbols([clear, clear], [], 1, minimumSlots: 10), snrDb: 25), mode, TrafficHz);
        Assert.Empty(tracker.TrafficFrequencies);
    }

    [Fact]
    public void Weak_signal_off_frequency_still_decodes()
    {
        var random = new Random(11);
        var call = DmrEncoder.VoiceCall(9, true, 3100, 1_234_567, 6, random);
        var text = DmrEncoder.ShortData(9, true, 3100, 1_234_567, "Weak and off tune");
        var found = Receive(Air(DmrEncoder.RepeaterSymbols(call, text, 9, minimumSlots: 100), snrDb: 11, seed: 4, carrierHz: -1200));
        var c = Assert.Single(found, a => a.Kind == DmrActivityKind.VoiceCall);
        Assert.Equal(1_234_567, c.Source);
        Assert.Equal(9, c.ColourCode);
        Assert.Contains(found, a => a.Text == "Weak and off tune");
    }

    // ---- Sensitivity ----

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        foreach (var snr in new[] { 4.0, 6, 8, 10, 12, 14, 16, 20 })
        {
            int calls = 0, ids = 0, texts = 0;
            const int Trials = 10;
            for (var t = 0; t < Trials; t++)
            {
                var random = new Random(100 + t);
                var call = DmrEncoder.VoiceCall(1, true, 91, 1000 + t, 6, random);
                var text = DmrEncoder.ShortData(1, false, 5, 6, $"Weak message {t:00}");
                var found = Receive(Air(DmrEncoder.RepeaterSymbols(call, text, 1, minimumSlots: 100), snrDb: snr, seed: t + (int)snr, carrierHz: 300));
                var c = found.Where(a => a.Kind == DmrActivityKind.VoiceCall).ToList();
                calls += c.Count == 1 ? 1 : 0;
                ids += c.Count == 1 && c[0].Source == 1000 + t && c[0].Destination == 91 ? 1 : 0;
                texts += found.Any(a => a.Text == $"Weak message {t:00}") ? 1 : 0;
            }

            output.WriteLine($"{snr,4} dB C/N in 12.5 kHz: one call {calls * 100 / Trials,3}%, IDs right {ids * 100 / Trials,3}%, short data {texts * 100 / Trials,3}%");
        }
    }
}
