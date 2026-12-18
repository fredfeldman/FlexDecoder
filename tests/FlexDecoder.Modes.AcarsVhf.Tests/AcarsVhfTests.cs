using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.AcarsVhf;
using FlexDecoder.Modes.Hfdl;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.AcarsVhf.Tests;

public sealed class AcarsVhfTests(ITestOutputHelper output)
{
    internal const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth.</summary>
    private const double NoiseBandwidthHz = 12_500;

    /// <summary>An ADS-C report from F-GXLI (Air France 1234) at 53.085°N 8.007°E, 07:15 past the hour.</summary>
    internal const string AdsC = "/XYTGL7X.ADS.F-GXLI0725BFC82D8D46BC46CC1D0D25B0182C2CC745807725965029EF880A40B791";

    internal static readonly DateTimeOffset Start = new(2026, 12, 8, 10, 20, 0, TimeSpan.Zero);

    internal static byte[] Downlink(string label = "B6", string text = AdsC, char block = '3', bool final = true) =>
        AcarsVhfLink.Block('2', ".F-GXLI", '!', label, block, "F67AAF1234" + text, final);

    internal static byte[] Uplink() => AcarsVhfLink.Block('2', ".N123AB", (char)0x15, "_d", 'A', null);

    private static readonly string LongText = string.Concat(Enumerable.Range(0, 21).Select(i => $"LINE {i:00} ")) + "END OF TEXT 01234567";

    internal static float[] Air(IEnumerable<byte[]> blocks, double? snrDb = null, int seed = 1, double carrierHz = 0, double depth = 0.6,
        double clockError = 0, AcarsBitCoding coding = AcarsBitCoding.Differential, double gapSeconds = 0.2)
    {
        var gap = new float[(int)(gapSeconds * Rate) * 2];
        var iq = new List<float>(gap);
        foreach (var b in blocks)
        {
            iq.AddRange(AcarsVhfEncoder.Encode(b, Rate, coding, depth, carrierHz, clockError));
            iq.AddRange(gap);
        }

        var result = iq.ToArray();
        if (snrDb is { } snr)
        {
            var random = new Random(seed);
            var sigma = Math.Sqrt(Math.Pow(10, -snr / 10) * Rate / NoiseBandwidthHz / 2);
            for (var i = 0; i < result.Length; i++)
            {
                result[i] += (float)(sigma * Gaussian(random));
            }
        }

        return result;
    }

    internal static double Gaussian(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    internal static List<AcarsVhfBlock> Receive(float[] iq, AcarsVhfReceiver? receiver = null)
    {
        receiver ??= new AcarsVhfReceiver(Rate);
        var blocks = new List<AcarsVhfBlock>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), blocks);
        }

        receiver.Flush(blocks);
        return blocks;
    }

    internal static List<DecodedMessage> Decode(float[] iq, AcarsVhfDecoderMode mode, bool probe = false)
    {
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(131_550_000, Rate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                messages.Add(m);
            }
        }, probe);
        using var decoder = mode.CreateDecoder(context);
        for (var i = 0; i < iq.Length; i += 4800)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(4800, iq.Length - i)), Start);
        }

        decoder.Flush();
        return messages;
    }

    [Fact]
    public void Block_octets_parse_with_a_good_bcs()
    {
        var a = HfdlPduParser.ParseAcars(Downlink(), downlink: true)!;
        Assert.True(a.CrcOk);
        Assert.True(a.IsDownlink);
        Assert.Equal("F-GXLI", a.Tail);
        Assert.Equal("B6", a.Label);
        Assert.Equal("F67A", a.MessageNumber);
        Assert.Equal("AF1234", a.FlightId);
        Assert.Equal(AdsC, a.Text);

        var u = HfdlPduParser.ParseAcars(Uplink(), downlink: false)!;
        Assert.True(u.CrcOk);
        Assert.False(u.IsDownlink);
        Assert.Equal('!', u.Ack);
        Assert.Equal("_d", u.Label);
    }

    [Fact]
    public void Every_character_has_odd_parity()
    {
        var b = Downlink();
        Assert.All(b[..^3], o => Assert.True(AcarsVhfLink.ParityOk(o)));
    }

    [Theory]
    [InlineData(AcarsBitCoding.Differential)]
    [InlineData(AcarsBitCoding.DifferentialInverted)]
    [InlineData(AcarsBitCoding.Direct)]
    public void Each_bit_coding_is_found(AcarsBitCoding coding)
    {
        var blocks = Receive(Air([Downlink(), Uplink()], coding: coding));
        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.True(b.CrcOk));
        Assert.All(blocks, b => Assert.Equal(coding, b.Coding));
        Assert.All(blocks, b => Assert.Equal(0, b.CorrectedBits));
        Assert.Equal(Downlink(), blocks[0].Octets);
        Assert.Equal(Uplink(), blocks[1].Octets);
    }

    [Theory]
    [InlineData(2000, 0.6, 0)]
    [InlineData(-2000, 0.6, 0)]
    [InlineData(0, 0.3, 0)]
    [InlineData(0, 0.95, 0)]
    [InlineData(500, 0.6, 1e-4)]
    [InlineData(500, 0.6, -1e-4)]
    public void Offsets_depths_and_clock_errors_decode_a_full_block(double carrierHz, double depth, double clockError)
    {
        var block = AcarsVhfLink.Block('2', ".F-GXLI", '!', "H1", '4', "F67BAF1234" + LongText);
        var blocks = Receive(Air([block, block], snrDb: 20, carrierHz: carrierHz, depth: depth, clockError: clockError));
        Assert.Equal(2, blocks.Count(b => b.CrcOk));
    }

    [Fact]
    public void A_bit_error_in_one_character_is_put_right()
    {
        var bits = AcarsVhfLink.Bits(Downlink());

        // Flip one bit of the 20th character after SOH: 128 pre-key bits, 5 sync characters.
        bits[128 + (5 * 8) + (20 * 8) + 2] ^= true;
        var iq = AcarsVhfEncoder.Am(AcarsVhfEncoder.Audio(AcarsVhfEncoder.Tones(bits), Rate), Rate);
        var lead = new float[(int)(0.2 * Rate) * 2];
        var block = Assert.Single(Receive([.. lead, .. iq, .. lead]));
        Assert.True(block.CrcOk);
        Assert.Equal(1, block.CorrectedBits);
        Assert.Equal(Downlink(), block.Octets);
    }

    [Fact]
    public void Ninety_percent_of_blocks_decode_at_8_dB()
    {
        var blocks = Enumerable.Range(0, 30).Select(i => i % 2 == 0 ? Downlink() : Uplink()).ToList();
        var got = Receive(Air(blocks, snrDb: 8, seed: 3, carrierHz: 300)).Count(b => b.CrcOk);
        Assert.True(got >= 27, $"{got} of 30");
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var random = new Random(9);
        var noise = new float[(int)(30 * Rate) * 2];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = (float)(0.3 * Gaussian(random));
        }

        var receiver = new AcarsVhfReceiver(Rate);
        Assert.Empty(Receive(noise, receiver));
        Assert.False(receiver.Busy);
        Assert.Equal(0, receiver.Blocks);
    }

    [Fact]
    public void Blocks_of_one_message_are_joined()
    {
        var first = Downlink("H1", "FIRST PART OF THE MESSAGE ", block: '1', final: false);
        var second = AcarsVhfLink.Block('2', ".F-GXLI", '!', "H1", '2', "F67BAF1234SECOND PART", final: true);
        var messages = Decode(Air([first, second], snrDb: 25), new AcarsVhfDecoderMode());

        Assert.Equal(2, messages.Count);
        Assert.Contains("part, more blocks follow", messages[0].Summary);
        Assert.Contains("FIRST PART OF THE MESSAGE SECOND PART", messages[1].Fields.Single(f => f.Key == "Text").Value);
        Assert.Contains("(2 blocks)", messages[1].Summary);
    }

    [Fact]
    public void Plug_in_reports_message_fields_and_snr()
    {
        var mode = new AcarsVhfDecoderMode();
        var heard = new List<AcarsVhfReception>();
        mode.MessageDecoded += (_, r) => heard.Add(r);
        var messages = Decode(Air([Downlink(), Uplink()], snrDb: 20), mode);

        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(AcarsVhfDecoderMode.ModeId, m.ModeId));
        Assert.StartsWith("Downlink ACARS F-GXLI AF1234 label B6: ADS-C", messages[0].Summary);
        Assert.StartsWith("Uplink ACARS N123AB label _d", messages[1].Summary);
        Assert.InRange(messages[0].SnrDb!.Value, 17, 23);
        Assert.Equal(2, heard.Count);
    }

    [Fact]
    public void Aircraft_go_to_the_tracker_and_trial_decodes_do_not()
    {
        var tracker = new AircraftTracker();
        var mode = new AcarsVhfDecoderMode(tracker);
        var iq = Air([Downlink()], snrDb: 25);

        Decode(iq, mode, probe: true);
        Assert.Empty(tracker.Snapshot());

        Decode(iq, mode);
        var a = Assert.Single(tracker.Snapshot());
        Assert.Equal("F-GXLI", a.Id);
        Assert.Equal("F-GXLI", a.Registration);
        Assert.Equal("AF1234", a.Flight);
        Assert.Equal(53.085, a.Position!.Value.Latitude, 0.01);
        Assert.Equal(8.007, a.Position.Value.Longitude, 0.01);
    }

    [Fact]
    public void An_aircraft_already_known_by_its_icao_address_keeps_its_entry()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("3965A1", Start.AddMinutes(-5), "F-GXLI"));
        Decode(Air([Downlink()], snrDb: 25), new AcarsVhfDecoderMode(tracker));

        var a = Assert.Single(tracker.Snapshot());
        Assert.Equal("3965A1", a.Id);
        Assert.Equal("AF1234", a.Flight);
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void Auto_channels_come_from_the_database_behind_the_switch()
    {
        var settings = new Settings();
        settings.Current.Region = RadioRegion.All;
        var mode = new AcarsVhfDecoderMode(null, settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.Contains(131_550_000.0, mode.AutoChannelFrequencies);
        Assert.Contains(131_725_000.0, mode.AutoChannelFrequencies);
        Assert.Contains(129_125_000.0, mode.AutoChannelFrequencies);
        Assert.DoesNotContain(mode.AutoChannelFrequencies, f => f is >= 136_700_000 and <= 136_975_000);

        settings.Current.Region = RadioRegion.Americas;
        Assert.DoesNotContain(131_725_000.0, mode.AutoChannelFrequencies);
        Assert.Contains(131_550_000.0, mode.AutoChannelFrequencies);

        settings.Current.AcarsVhf.Enabled = false;
        Assert.Empty(mode.AutoChannelFrequencies);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        var blocks = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? Downlink() : Uplink()).ToList();
        foreach (var snr in new[] { 4.0, 6, 8, 10, 12, 14 })
        {
            var got = Receive(Air(blocks, snrDb: snr, seed: (int)snr, carrierHz: 500)).Count(b => b.CrcOk);
            output.WriteLine($"{snr,4} dB: {got * 100 / blocks.Count,3}%");
        }
    }
}
