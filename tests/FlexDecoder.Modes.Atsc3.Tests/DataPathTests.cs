using System.Net;
using System.Numerics;
using FlexDecoder.Core.Decoding;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>The PLP data path end to end: frames with real subframes, their PLPs decoded down to LLS.</summary>
public sealed class DataPathTests
{
    [Theory]
    [InlineData(0, 3)]  // no time interleaving
    [InlineData(1, 4)]  // CTI, 512 rows: the first frames fill the interleaver
    [InlineData(2, 2)]  // HTI, two TI Blocks, cell interleaver
    public void Lls_comes_through_each_time_interleaver(int tiMode, int frames)
    {
        var run = PlpFrames.Run(PlpFrames.Single(tiMode), frames, seed: 10 + tiMode);
        Assert.Equal(0, run.FailedBlocks);
        Assert.True(run.Blocks > 0);
        Assert.Contains(run.Tables, t => t.TableId == LlsTable.SltId);
        Assert.Contains(run.Tables, t => t.TableId == LlsTable.SystemTimeId);
    }

    [Fact]
    public void Boundary_symbols_dispersed_plps_and_two_subframes()
    {
        var run = PlpFrames.Run(PlpFrames.Mixed(), 2, seed: 21);
        Assert.True(run.FailedBlocks == 0, run.PerPlp);
        Assert.Contains(run.Tables, t => t.TableId == LlsTable.SltId);
        // Every PLP decodes, not only the one with LLS.
        Assert.Equal(3, run.PlpsDecoded);
    }

    [Fact]
    public void Lls_survives_noise_multipath_and_frequency_offset()
    {
        var run = PlpFrames.Run(PlpFrames.Single(0), 3, seed: 31, snrDb: 12, paths: [(0, 1.0), (13, 0.5), (90, 0.25)], offsetHz: 37);
        Assert.Equal(0, run.FailedBlocks);
        Assert.Contains(run.Tables, t => t.TableId == LlsTable.SltId);
    }

    [Theory]
    [InlineData(6_912_000, 0)]
    [InlineData(8_000_000, 1)]
    public void Channel_decoder_reports_lls_tables_from_the_air(double rate, int tiMode)
    {
        // Back-to-back frames, a carrier offset, a different sample rate and noise, as a receiver sees them.
        var signal = PlpFrames.Signal(PlpFrames.Single(tiMode), tiMode == 1 ? 4 : 3, seed: 41);
        var iq = new float[2 * (signal.Length + 200_000)];
        var random = new Random(41);
        for (int i = 0; i < iq.Length / 2; i++)
        {
            var x = i >= 100_000 && i - 100_000 < signal.Length ? signal[i - 100_000] : Complex.Zero;
            iq[2 * i] = (float)x.Real;
            iq[(2 * i) + 1] = (float)x.Imaginary;
        }
        iq = TestSignal.AddNoise(TestSignal.Resample(TestSignal.Shift(iq, -1_234, 6_912_000), 6_912_000, rate), 25, 42);

        // No real-time limit: on a slow or busy machine it would skip the FEC Blocks this test needs.
        var mode = new Atsc3DecoderMode { PlpDecodeShare = 0 };
        var lls = new List<Atsc3LlsReception>();
        mode.LlsDecoded += (_, r) => lls.Add(r);
        var events = new List<DecodeEvent>();
        using (var decoder = mode.CreateDecoder(new ChannelContext(557e6, rate, "test", events.Add)))
        {
            var start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < iq.Length; i += 200_000)
                decoder.Process(iq.AsSpan(i, Math.Min(200_000, iq.Length - i)), start + TimeSpan.FromSeconds(i / 2 / rate));
        }

        Assert.Contains(lls, r => r.Lls.Table.TableId == LlsTable.SltId && r.PlpId == 0);
        var messages = events.OfType<DecodedMessage>().ToList();
        var slt = Assert.Single(messages, m => m.Summary.Contains("SLT") || m.Summary.Contains("Service List"));
        Assert.Contains("KTST", string.Join(" ", slt.Fields.Select(f => f.Value)));
    }

    [Fact]
    public void Cti_deinterleaver_delays_every_cell_by_rows_times_rows_less_one()
    {
        var tx = new ConvolutionalInterleaver<int>(7, false);
        var rx = new ConvolutionalInterleaver<int>(7, true);
        tx.Clear(-1);
        rx.Clear(-1);
        var output = Enumerable.Range(0, 200).Select(i => rx.Push(tx.Push(i))).ToArray();
        for (int i = 42; i < 200; i++)
            Assert.Equal(i - 42, output[i]);
    }

    [Fact]
    public void Cell_interleaver_shifts_match_the_standard()
    {
        // A/322 §7.1.5.2: N_cells 10800 gives shifts 0, 8192, 4096, 2048, 10240, 6144, 1024, 9216.
        Assert.Equal([0, 8192, 4096, 2048, 10240, 6144, 1024, 9216], HybridInterleaver.Shifts(10800, 8));
        foreach (int n in new[] { 2025, 3240, 5400, 8100, 10800, 16200, 32400 })
        {
            var l0 = HybridInterleaver.BasePermutation(n);
            Assert.Equal(n, l0.Distinct().Count());
            Assert.True(l0.All(v => v >= 0 && v < n));
        }
    }

    [Fact]
    public void Twisted_block_interleaver_inverts_with_virtual_blocks()
    {
        Assert.Equal([2, 2, 3], HybridInterleaver.TiBlockSizes(7, 3));
        var cells = Enumerable.Range(0, 5 * 2025).ToArray();
        var interleaved = HybridInterleaver.InterleaveTiBlock(cells, 2025, 7, true);
        Assert.NotEqual(cells, interleaved);
        Assert.Equal(cells, HybridInterleaver.DeinterleaveTiBlock(interleaved, 2025, 7, true));
    }
}

/// <summary>Multi-frame PLP test signals and a receiver chain for them.</summary>
internal static class PlpFrames
{
    public sealed record Result(int Blocks, int FailedBlocks, List<LlsTable> Tables, int PlpsDecoded, string PerPlp, int LostFrames = 0)
    {
        public List<SlsReception> Sls { get; init; } = [];
        public List<MmtSlsReception> Mmt { get; init; } = [];
    }

    /// <summary>A frame description and the PLPs' transmitters, made afresh for each frame.</summary>
    public sealed record Config(BootstrapInfo Info, Func<FrameLayout?, (L1Basic Basic, L1Detail Detail)> Build)
    {
        /// <summary>Each PLP's Baseband Packets by PLP id and packet length; <see cref="Packets"/> when null.</summary>
        public Func<int, int, Func<byte[]>>? Source { get; init; }
    }

    public static BootstrapInfo Info => TestFrames.Info(0x1B); // 8K GI6_1536, preamble D_X 4, L1-Basic mode 3

    private static L1Basic Basic() => new() { LlsFlag = true, FrameLengthMode = 1, PreambleReducedCarriers = 0, L1DetailFecType = 2 };

    /// <summary>One subframe of 8K SP4_2, one PLP across all of it in the given time interleaver mode and coding.</summary>
    public static Config Single(int tiMode, int fecType = 0, int mod = 1, int cod = 6, int symbols = 40) => new(Info, layout =>
    {
        var basic = Basic();
        var sub = new L1DetailSubframe { FftSize = 0, GuardInterval = 6, NumOfdmSymbols = symbols - 1, ScatteredPilotPattern = 2, ScatteredPilotBoost = 2, FrequencyInterleaver = true };
        var plp = new L1DetailPlp { Id = 0, LlsFlag = true, FecType = fecType, Mod = mod, Cod = cod, TiMode = tiMode, CtiDepth = 0, HtiNumTiBlocks = 1, HtiNumFecBlocksMax = 30, HtiCellInterleaver = true };
        sub.Plps.Add(plp);
        var detail = new L1Detail { Bsid = 0x1234, Subframes = [sub] };
        int cells = layout?.SubframeCells(0) ?? 1;
        int block = PlpCoding.From(fecType, mod, cod)!.Cells;
        plp.Size = tiMode == 2 ? cells / block * block : cells;
        if (tiMode == 2)
            plp.HtiNumFecBlocksMax = plp.Size / block - 1;
        return (basic, detail);
    });

    /// <summary>
    /// Two subframes: the first 8K SP4_2 with boundary symbols and null cells holding a
    /// non-dispersed LLS PLP and a dispersed one; the second 16K SP8_2 with a third PLP.
    /// </summary>
    public static Config Mixed() => new(Info, layout =>
    {
        var basic = Basic();
        var s0 = new L1DetailSubframe
        {
            FftSize = 0, GuardInterval = 6, NumOfdmSymbols = 23, ScatteredPilotPattern = 2, ScatteredPilotBoost = 1,
            FrequencyInterleaver = true, SbsFirst = true, SbsLast = true, SbsNullCells = 301, SubframeMultiplex = false,
        };
        var s1 = new L1DetailSubframe { FftSize = 1, GuardInterval = 6, NumOfdmSymbols = 11, ScatteredPilotPattern = 6, ScatteredPilotBoost = 3, FrequencyInterleaver = false };
        int c0 = layout?.SubframeCells(0) ?? 200_000, c1 = layout?.SubframeCells(1) ?? 200_000;
        int half = c0 / 2;
        s0.Plps.Add(new L1DetailPlp { Id = 0, LlsFlag = true, FecType = 0, Mod = 0, Cod = 4, Start = 0, Size = half });
        int interval = (c0 - half) / 8;
        s0.Plps.Add(new L1DetailPlp { Id = 1, FecType = 2, Mod = 2, Cod = 8, Start = half, Size = (interval - 13) * 8, Type = 1, NumSubslices = 7, SubsliceInterval = interval });
        s1.Plps.Add(new L1DetailPlp { Id = 2, FecType = 1, Mod = 3, Cod = 9, Start = 1000, Size = c1 - 2000, TiMode = 1, CtiDepth = 0 });
        return (basic, new L1Detail { Bsid = 0x1234, Subframes = [s0, s1] });
    });

    /// <summary>Frames back to back at the post-bootstrap rate.</summary>
    public static Complex[] Signal(Config config, int frames, int seed)
    {
        var transmitters = new Dictionary<int, PlpTransmitter>();
        var output = new List<Complex>();
        for (int f = 0; f < frames; f++)
        {
            var (b0, d0) = config.Build(null);
            var (basic, detail) = config.Build(FrameModulator.Prepare(config.Info, b0, d0));
            var (samples, _, _) = FrameModulator.Frame(config.Info, basic, detail, (s, plp) =>
            {
                if (!transmitters.TryGetValue(plp.Id, out var tx))
                {
                    var coding = PlpCoding.From(plp.FecType, plp.Mod, plp.Cod)!;
                    transmitters[plp.Id] = tx = new PlpTransmitter((config.Source ?? ((id, n) => Packets(n, id)))(plp.Id, coding.PayloadBytes));
                }
                return tx.Next(plp);
            }, seed + f);
            output.AddRange(samples);
        }
        return [.. output];
    }

    public static Result Run(Config config, int frames, int seed, double? snrDb = null, (int Delay, double Gain)[]? paths = null, double offsetHz = 0)
    {
        var transmitters = new Dictionary<int, PlpTransmitter>();
        var receivers = new Dictionary<int, PlpReceiver>();
        var lls = new Dictionary<int, LlsReceiver>();
        var decodedPlps = new HashSet<int>();
        var tables = new List<LlsTable>();
        var slsReceiver = new SlsReceiver();
        var sls = new List<SlsReception>();
        var mmtReceiver = new MmtSlsReceiver();
        var mmt = new List<MmtSlsReception>();
        var random = new Random(seed);
        double rate = config.Info.PostBootstrapSampleRateHz!.Value;
        int lost = 0;

        for (int f = 0; f < frames; f++)
        {
            var (b0, d0) = config.Build(null);
            var layout = FrameModulator.Prepare(config.Info, b0, d0);
            var (basic, detail) = config.Build(layout);
            Assert.Equal(layout.SubframeCells(0), FrameModulator.Prepare(config.Info, basic, detail).SubframeCells(0));
            var (samples, start, _) = FrameModulator.Frame(config.Info, basic, detail, (s, plp) =>
            {
                if (!transmitters.TryGetValue(plp.Id, out var tx))
                {
                    var coding = PlpCoding.From(plp.FecType, plp.Mod, plp.Cod)!;
                    transmitters[plp.Id] = tx = new PlpTransmitter((config.Source ?? ((id, n) => Packets(n, id)))(plp.Id, coding.PayloadBytes));
                }
                return tx.Next(plp);
            }, seed + f);

            var received = samples;
            if (paths is not null || snrDb is not null)
                received = TestFrames.Channel(samples, snrDb ?? 60, random, paths ?? [(0, 1.0)]);
            if (offsetHz != 0)
                received = [.. received.Select((x, t) => x * Complex.FromPolarCoordinates(1, 2 * Math.PI * offsetHz * t / rate))];
            // The bootstrap measures the offset; take it out as the receiver does, leaving a little behind.
            if (offsetHz != 0)
                received = [.. received.Select((x, t) => x * Complex.FromPolarCoordinates(1, -2 * Math.PI * (offsetHz - 3) * t / rate))];

            var l1 = PreambleDemodulator.Decode(received.AsSpan(start), config.Info.Preamble!);
            if (l1?.Detail is null)
            {
                lost++;
                foreach (var rx in receivers.Values)
                    rx.Reset();
                continue;
            }
            var rxLayout = FrameLayout.Create(config.Info.Preamble!, l1.Basic, l1.Detail!, out var problem);
            Assert.Null(problem);
            var decoder = new FrameDecoder(rxLayout!, l1, _ => true);
            decoder.Push(received.AsSpan(start));
            Assert.True(decoder.Done);
            foreach (var part in decoder.Take())
            {
                if (!receivers.TryGetValue(part.Plp.Id, out var rx))
                {
                    receivers[part.Plp.Id] = rx = new PlpReceiver { GiveUpAfter = 0, MaxIterations = 50 };
                    lls[part.Plp.Id] = new LlsReceiver { Datagram = d => { sls.AddRange(slsReceiver.Push(d)); mmt.AddRange(mmtReceiver.Push(d)); } };
                }
                foreach (var block in rx.Push(part.Plp, part.Cells, continuous: f > 0 && lost == 0))
                {
                    if (block?.Packet is { } packet)
                    {
                        decodedPlps.Add(part.Plp.Id);
                        foreach (var r in lls[part.Plp.Id].Push(packet))
                        {
                            tables.Add(r.Table);
                            if (r.Table.Slt is { } slt)
                            {
                                slsReceiver.Services(slt);
                                mmtReceiver.Services(slt);
                            }
                        }
                    }
                    else
                        lls[part.Plp.Id].Gap();
                }
            }
        }
        return new Result(receivers.Values.Sum(r => r.Blocks), receivers.Values.Sum(r => r.FailedBlocks), tables, decodedPlps.Count,
            string.Join("; ", receivers.OrderBy(r => r.Key).Select(r => $"PLP {r.Key}: {r.Value.FailedBlocks}/{r.Value.Blocks} failed")), lost) { Sls = sls, Mmt = mmt };
    }

    /// <summary>
    /// One 8K SP4_2 subframe and two PLPs: PLP 0 carries LLS (the SLT of <see cref="SlsSamples"/>
    /// and an LMT putting its ROUTE and MMTP SLS sessions in PLP 1), PLP 1 the SLS of both Services
    /// and some other traffic.
    /// </summary>
    public static Config Services(int slsMod = 1, int slsCod = 6) => new(Info, layout =>
    {
        var basic = Basic();
        var sub = new L1DetailSubframe { FftSize = 0, GuardInterval = 6, NumOfdmSymbols = 39, ScatteredPilotPattern = 2, ScatteredPilotBoost = 2, FrequencyInterleaver = true };
        int cells = layout?.SubframeCells(0) ?? 200_000;
        int first = cells / 3;
        sub.Plps.Add(new L1DetailPlp { Id = 0, LlsFlag = true, FecType = 0, Mod = 1, Cod = 6, Start = 0, Size = first });
        sub.Plps.Add(new L1DetailPlp { Id = 1, FecType = 0, Mod = slsMod, Cod = slsCod, Start = first, Size = cells - first });
        return (basic, new L1Detail { Bsid = 0x1234, Subframes = [sub] });
    })
    { Source = (plp, length) => plp == 0 ? LlsWithLmt(length) : SlsTraffic(length) };

    private static Func<byte[]> Repeating(int length, Func<int, List<byte[]>> alp)
    {
        var queue = new Queue<byte[]>();
        int n = 0;
        return () =>
        {
            if (queue.Count == 0)
            {
                foreach (var packet in Alp.ToBasebandPackets(alp(n++), length))
                    queue.Enqueue(packet);
                queue.Enqueue(BasebandHeader.Build(BasebandHeader.NoPacketStarts, 0, length)); // padding
            }
            return queue.Dequeue();
        };
    }

    public static Func<byte[]> LlsWithLmt(int length) => Repeating(length, n =>
    {
        var lmt = new LinkMappingTable(
        [
            new(1, SlsSamples.Source, SlsSamples.SlsAddress, 49152, SlsSamples.SlsPort, null, null),
            new(1, MmtpSamples.Source, MmtpSamples.Address, 49152, MmtpSamples.Port, null, null),
        ]);
        return
        [
            Alp.Single(AlpPacketType.Ipv4, new UdpDatagram(IPAddress.Parse("172.16.200.1"), UdpDatagram.LlsAddress, 49152, UdpDatagram.LlsPort,
                LlsTable.Build(LlsTable.SltId, 1, 1, 3, SlsSamples.Slt().ToXml())).ToIpv4(identification: n)),
            Alp.Single(AlpPacketType.LinkLayerSignaling, lmt.ToBytes(), signalingType: LinkMappingTable.SignalingType),
        ];
    });

    public static Func<byte[]> SlsTraffic(int length) => Repeating(length, n =>
    {
        var alp = SlsSamples.Datagrams(version: 1).Concat(MmtpSamples.Datagrams(1))
            .Select((d, i) => Alp.Single(AlpPacketType.Ipv4, d.ToIpv4(identification: (n * 64) + i))).ToList();
        // Media-like traffic to another port of the same address, which the SLS receiver passes over.
        var other = new byte[1200];
        new Random(n).NextBytes(other);
        alp.Insert(1, Alp.Single(AlpPacketType.Ipv4, new UdpDatagram(SlsSamples.Source, SlsSamples.SlsAddress, 49152, 5002,
            LctPacket.Build(128, 10, n, 0, other, other.Length, true)).ToIpv4(identification: n)));
        return alp;
    });

    /// <summary>Baseband Packets carrying an SLT and a SystemTime table over and over, then padding.</summary>
    public static Func<byte[]> Packets(int length, int plp)
    {
        var slt = new ServiceListTable([0x1234], [new SltService(5001 + plp, 0, 1) { MajorChannelNo = 7, MinorChannelNo = 1, ShortServiceName = "KTST" }]);
        var time = new SystemTimeFragment(37);
        var queue = new Queue<byte[]>();
        int n = 0;
        return () =>
        {
            if (queue.Count == 0)
            {
                byte[] Ip(byte[] table) => Alp.Single(AlpPacketType.Ipv4,
                    new UdpDatagram(IPAddress.Parse("172.16.200.1"), UdpDatagram.LlsAddress, 49152, UdpDatagram.LlsPort, table).ToIpv4(identification: n));
                var alp = new List<byte[]>
                {
                    Ip(LlsTable.Build(LlsTable.SltId, 1, 1, 3, slt.ToXml())),
                    Ip(LlsTable.Build(LlsTable.SystemTimeId, 1, 1, 0, time.ToXml())),
                };
                foreach (var packet in Alp.ToBasebandPackets(alp, length))
                    queue.Enqueue(packet);
                queue.Enqueue(BasebandHeader.Build(BasebandHeader.NoPacketStarts, 0, length)); // padding
                n++;
            }
            return queue.Dequeue();
        };
    }
}
