using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Model;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.DStar.Tests;

public sealed class DStarTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth: about what a 6.25 kHz D-STAR channel occupies.</summary>
    private const double NoiseBandwidthHz = 6_250;

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);

    /// <summary>A call through repeater W1ABC B.</summary>
    private static readonly DStarHeader ViaRepeater = new(0x40, 0, 0, "W1ABC  G", "W1ABC  B", "CQCQCQ  ", "N0CALL  ", "ID51");

    private static readonly DStarHeader Direct = new(0x00, 0, 0, "DIRECT  ", "DIRECT  ", "CQCQCQ  ", "K1XYZ   ", "    ");

    private const string Nmea = "$GPRMC,123519,A,4807.038,N,01131.000,E,022.4,084.4,230394,003.1,W*6A";

    private static string Dprs()
    {
        const string packet = "N0CALL-B>API51,DSTAR*:!4903.50N/07201.75W[/Hello";
        return $"$$CRC{DStar.Crc(Encoding.ASCII.GetBytes(packet + "\r")):X4},{packet}\r";
    }

    private static float[] Air(DStarHeader header, IReadOnlyList<byte[]> slow, int frames, double? snrDb = null, int seed = 1, double carrierHz = 0,
        bool inverted = false, double ppm = 0, bool withHeader = true, bool end = true, double deviationHz = DStar.DeviationHz)
    {
        var bits = DStarEncoder.Bits(header, slow, frames, seed, withHeader, end);
        var iq = new List<float>(new float[(int)(0.2 * Rate) * 2]);
        iq.AddRange(DStarEncoder.Iq(bits, Rate, carrierHz, inverted, ppm, deviationHz));
        iq.AddRange(new float[(int)(0.3 * Rate) * 2]);
        var result = iq.ToArray();
        if (snrDb is { } snr)
        {
            AddNoise(result, snr, seed);
        }

        return result;
    }

    private static void AddNoise(float[] iq, double snrDb, int seed)
    {
        var random = new Random(seed + 1000);
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) * Rate / NoiseBandwidthHz / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(sigma * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        }
    }

    private static List<DStarTransmission> Receive(float[] iq)
    {
        var receiver = new DStarReceiver(Rate);
        var found = new List<DStarTransmission>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), found);
        }

        receiver.Flush(found);
        return found;
    }

    [Fact]
    public void The_scrambler_gives_the_slow_data_bytes()
    {
        var pn = DStar.ToBytes(DStar.Scrambler(24));
        Assert.Equal(DStar.DataScramble, pn);
    }

    [Fact]
    public void The_crc_is_ccitt_lsb_first_from_ffff_inverted()
    {
        // The usual check value of this CRC (CRC-16/X-25).
        Assert.Equal(0x906E, DStar.Crc("123456789"u8));
    }

    [Fact]
    public void The_interleaver_follows_the_matrix()
    {
        Assert.Equal(new[] { 0, 24, 48, 72 }, DStar.Interleave.Take(4));
        Assert.Equal(648, DStar.Interleave[27]);
        Assert.Equal(1, DStar.Interleave[28]);
        Assert.Equal(12, DStar.Interleave[12 * 28]);
        Assert.Equal(659, DStar.Interleave[(12 * 28) - 1]);
        Assert.Equal(647, DStar.Interleave[^1]);
        Assert.Equal(Enumerable.Range(0, 660), DStar.Interleave.Order());
    }

    [Fact]
    public void Header_coding_round_trip_and_correction()
    {
        var bytes = ViaRepeater.ToBytes();
        Assert.True(DStar.HeaderCrcOk(bytes));
        var sent = DStar.EncodeHeader(bytes);
        Assert.Equal(660, sent.Length);
        var soft = sent.Select(b => b ? 1f : -1f).ToArray();
        Assert.Equal(bytes, DStar.DecodeHeader(soft, out var corrected));
        Assert.Equal(0, corrected);

        // Twenty errors spread by the interleaver are put right.
        var random = new Random(5);
        foreach (var k in Enumerable.Range(0, 660).OrderBy(_ => random.Next()).Take(20))
        {
            soft[k] = -soft[k];
        }

        Assert.Equal(ViaRepeater, DStarHeader.Parse(DStar.DecodeHeader(soft, out corrected)));
        Assert.Equal(20, corrected);
    }

    [Fact]
    public void Header_fields_and_flags()
    {
        var h = DStarHeader.Parse(ViaRepeater.ToBytes())!;
        Assert.Equal("N0CALL /ID51", h.From);
        Assert.True(h.ViaRepeater);
        Assert.True(h.ViaGateway);
        Assert.False(h.Urgent);
        var urgent = DStarHeader.Parse((Direct with { Flag1 = 0x08 }).ToBytes())!;
        Assert.True(urgent.Urgent);
        Assert.False(urgent.ViaRepeater);

        var bad = ViaRepeater.ToBytes();
        bad[30] ^= 1;
        Assert.Null(DStarHeader.Parse(bad));
    }

    [Fact]
    public void Slow_data_message_gps_and_header()
    {
        var slow = new DStarSlowData();
        var blocks = DStarEncoder.SlowData("Hello from D-STAR", ViaRepeater, Nmea + "\r");
        slow.Sync();
        foreach (var block in blocks)
        {
            slow.Add([.. block.Take(3).Select((b, i) => (byte)(b ^ DStar.DataScramble[i]))]);
            slow.Add([.. block.Skip(3).Select((b, i) => (byte)(b ^ DStar.DataScramble[i]))]);
        }

        Assert.Equal("Hello from D-STAR", slow.Message);
        Assert.True(slow.MessageComplete);
        Assert.Equal(ViaRepeater, slow.Header);
        Assert.Equal([Nmea], slow.GpsLines);
    }

    [Fact]
    public void Positions_from_nmea_and_dprs()
    {
        var p = DStarDecoderMode.ReadPositions([Nmea, Dprs().TrimEnd('\r')]);
        Assert.Equal(2, p.Count);
        Assert.Equal(48.1173, p[0].Position.Latitude, 3);
        Assert.Equal(11.5167, p[0].Position.Longitude, 3);
        Assert.Equal("D-PRS", p[1].Source);
        Assert.Equal(49.0583, p[1].Position.Latitude, 3);
        Assert.Equal(-72.0292, p[1].Position.Longitude, 3);

        // A bad NMEA checksum is refused.
        Assert.Empty(DStarDecoderMode.ReadPositions([Nmea[..^1] + "B"]));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 1500, 0)]
    [InlineData(false, -1500, 0)]
    [InlineData(false, 0, 200)]
    [InlineData(false, 0, -200)]
    public void A_transmission_with_its_header_message_and_position(bool inverted, double carrierHz, double ppm)
    {
        var slow = DStarEncoder.SlowData("Hello from D-STAR", ViaRepeater, Dprs());
        var t = Receive(Air(ViaRepeater, slow, 150, snrDb: 20, carrierHz: carrierHz, inverted: inverted, ppm: ppm)).Single();
        Assert.Equal(ViaRepeater, t.Header);
        Assert.Equal(DStarHeaderSource.Radio, t.HeaderSource);
        Assert.Equal("Hello from D-STAR", t.Message);
        Assert.Contains(t.GpsLines, l => l.StartsWith("$$CRC", StringComparison.Ordinal));
        Assert.Equal(DStarEnd.EndPattern, t.End);
        Assert.Equal(inverted, t.Inverted);
        Assert.InRange(t.Frames, 149, 151);
    }

    [Fact]
    public void Joining_late_takes_the_header_from_slow_data()
    {
        var slow = DStarEncoder.SlowData("Late", ViaRepeater);
        var t = Receive(Air(ViaRepeater, slow, 120, snrDb: 20, withHeader: false)).Single();
        Assert.Equal(DStarHeaderSource.SlowData, t.HeaderSource);
        Assert.Equal(ViaRepeater, t.Header);
    }

    [Fact]
    public void A_signal_that_stops_ends_on_lost_sync()
    {
        // Then 2 s of noise: the carrier has gone.
        var iq = Air(Direct, [], 80, snrDb: 20, end: false);
        var tail = new float[(int)(2 * Rate) * 2];
        AddNoise(tail, 20, 9);
        for (var i = 0; i < tail.Length; i++)
        {
            tail[i] *= 0.1f;
        }

        var t = Receive([.. iq, .. tail]).Single();
        Assert.Equal(DStarEnd.LostSync, t.End);
        Assert.Equal(Direct, t.Header);
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var noise = new float[(int)(60 * Rate) * 2];
        AddNoise(noise, 0, 3);
        Assert.Empty(Receive(noise));
    }

    [Fact]
    public void Headers_at_eight_db()
    {
        var got = Enumerable.Range(0, 20).Count(seed =>
            Receive(Air(ViaRepeater, [], 30, snrDb: 8, seed: seed, carrierHz: 500)).Any(t => t.HeaderSource == DStarHeaderSource.Radio && t.Header == ViaRepeater));
        output.WriteLine($"{got} of 20");
        Assert.True(got >= 18);
    }

    [Fact]
    public void Plug_in_message()
    {
        var mode = new DStarDecoderMode();
        var heard = new List<DStarReception>();
        mode.TransmissionDecoded += (_, r) => heard.Add(r);
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(145_670_000, Rate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                messages.Add(m);
            }
        });
        using (var decoder = mode.CreateDecoder(context))
        {
            var iq = Air(ViaRepeater, DStarEncoder.SlowData("Hello", null, Dprs()), 200, snrDb: 20);
            for (var i = 0; i < iq.Length; i += 4800)
            {
                decoder.Process(iq.AsSpan(i, Math.Min(4800, iq.Length - i)), Start);
            }

            decoder.Flush();
        }

        foreach (var x in messages)
        {
            output.WriteLine(x.Summary + " | " + string.Join("; ", x.Fields.Select(f => f.Key + "=" + f.Value)));
        }

        var m = Assert.Single(messages);
        Assert.Equal("dstar", m.ModeId);
        Assert.Equal("N0CALL /ID51 → CQCQCQ via W1ABC  B, \"Hello\", at 49.06° N, 72.03° W, 4.0 s", m.Summary);
        Assert.Contains(m.Fields, f => f.Key == "Route" && f.Value == "through gateway W1ABC  G");
        Assert.InRange(m.SnrDb ?? 0, 17, 23);
        Assert.Single(heard);
        Assert.Single(heard[0].Positions);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        foreach (var snr in new[] { 2.0, 4, 6, 8, 10 })
        {
            int header = 0, message = 0;
            for (var seed = 0; seed < 20; seed++)
            {
                var t = Receive(Air(ViaRepeater, DStarEncoder.SlowData("Sweep message 12345"), 60, snrDb: snr, seed: seed, carrierHz: 500)).FirstOrDefault();
                header += t is { HeaderSource: DStarHeaderSource.Radio } && t.Header == ViaRepeater ? 1 : 0;
                message += t?.Message == "Sweep message 12345" ? 1 : 0;
            }

            output.WriteLine($"{snr,4} dB: radio header {header * 5,3}%, message {message * 5,3}%");
        }
    }
}
