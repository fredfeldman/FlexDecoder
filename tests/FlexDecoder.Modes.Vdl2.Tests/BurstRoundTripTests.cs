using System.Numerics;
using System.Text;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Vdl2;

namespace FlexDecoder.Modes.Vdl2.Tests;

/// <summary>Synthetic VDL2 bursts, modulated as a transmitter would, through the channel decoder at 48 kHz.</summary>
public class BurstRoundTripTests
{
    private const double ChannelRate = 48_000;
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 19, 53, 18, TimeSpan.Zero);

    [Fact]
    public void Decodes_an_acars_downlink_burst()
    {
        var frame = AcarsFrame(".N12345", "H1", '3', "M01A", "AB1234", "POSITION REPORT 4012N07345W FL350");
        var signal = new SignalBuilder(seed: 1, snrDb: 25, offsetHz: 350);
        signal.Silence(0.05);
        signal.Burst([frame]);
        signal.Silence(0.05);

        var messages = Decode(signal.Samples());

        var m = Assert.Single(messages);
        Assert.Equal(Vdl2DecoderMode.ModeId, m.ModeId);
        Assert.Contains("N12345", m.Summary);
        Assert.Contains("AB1234", m.Summary);
        Assert.Contains(m.Fields, f => f.Key == "Text" && f.Value.Contains("POSITION REPORT"));
        Assert.Contains(m.Fields, f => f.Key == "From" && f.Value == "Aircraft ABCDEF");
        Assert.InRange((m.Time - Start).TotalSeconds, 0.045, 0.06);
        Assert.True(m.SnrDb > 15);
    }

    [Fact]
    public void Decodes_a_long_burst_of_several_rs_blocks_and_two_frames()
    {
        var info = new byte[560];
        new Random(9).NextBytes(info);
        var first = Frame(new Vdl2Address(4, 0x10A3F1), new Vdl2Address(1, 0xABCDEF), 0x20, info);
        var second = Frame(new Vdl2Address(4, 0x10A3F1), new Vdl2Address(1, 0xABCDEF), 0x31, []);
        var signal = new SignalBuilder(seed: 2, snrDb: 22, offsetHz: -500);
        signal.Silence(0.02);
        signal.Burst([first, second]);
        signal.Silence(0.03);

        var messages = Decode(signal.Samples());

        Assert.Equal(2, messages.Count);
        Assert.Contains("560 octets", messages[0].Summary);
        Assert.Contains("RR N(R)=1 P/F", messages[1].Summary);
    }

    [Fact]
    public void Decodes_bursts_one_after_another()
    {
        var signal = new SignalBuilder(seed: 3, snrDb: 20, offsetHz: 100);
        for (var i = 0; i < 4; i++)
        {
            signal.Silence(0.01 + (0.003 * i));
            signal.Burst([AcarsFrame(".N" + (100 + i), "5D", '1', "M0" + i + "A", "AA0049", "KDFWA04" + i)]);
        }

        signal.Silence(0.02);

        var messages = Decode(signal.Samples());

        Assert.Equal(["N100", "N101", "N102", "N103"], messages.Select(m => m.Fields.First(f => f.Key == "Registration").Value));
    }

    [Theory]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    public void Decodes_bursts_whose_phase_wanders_too_fast_for_the_loop(int seed)
    {
        var signal = new SignalBuilder(seed, snrDb: 30, offsetHz: 200, wander: 0.08);
        for (var i = 0; i < 5; i++)
        {
            signal.Silence(0.02);
            signal.Burst([AcarsFrame(".N" + (100 + i), "5D", '1', "M0" + i + "A", "AA0049", "KDFWA04" + i)]);
        }

        signal.Silence(0.02);

        var messages = Decode(signal.Samples());

        Assert.Equal(["N100", "N101", "N102", "N103", "N104"], messages.Select(m => m.Fields.First(f => f.Key == "Registration").Value));
    }

    [Fact]
    public void Noise_alone_decodes_nothing()
    {
        var signal = new SignalBuilder(seed: 4, snrDb: 20, offsetHz: 0);
        signal.Silence(3);
        Assert.Empty(Decode(signal.Samples()));
    }

    [Fact]
    public void Joins_an_acars_message_sent_in_three_blocks()
    {
        var signal = new SignalBuilder(seed: 5, snrDb: 22, offsetHz: 200);
        signal.Silence(0.01);
        signal.Burst([AcarsFrame(".N810AN", "H1", '1', "D31A", "AA0049", "#DFBFIRST PART/", final: false)]);
        signal.Silence(0.02);
        signal.Burst([AcarsFrame(".N810AN", "H1", '2', "D31B", "AA0049", "SECOND PART/", final: false)]);
        signal.Silence(0.02);
        signal.Burst([AcarsFrame(".N810AN", "H1", '3', "D31C", "AA0049", "LAST PART")]);
        signal.Silence(0.02);

        var messages = Decode(signal.Samples());

        Assert.Equal(3, messages.Count);
        Assert.Equal("part, more follow", Field(messages[0], "Blocks"));
        Assert.Equal("part, more follow", Field(messages[1], "Blocks"));
        Assert.Equal("3", Field(messages[2], "Blocks"));
        Assert.Equal("#DFBFIRST PART/SECOND PART/LAST PART", Field(messages[2], "Text"));
        Assert.Contains("(3 blocks)", messages[2].Summary);
        Assert.Contains("joined from 3 blocks", messages[2].Raw);
    }

    [Fact]
    public void Marks_a_last_block_whose_start_was_missed()
    {
        var signal = new SignalBuilder(seed: 6, snrDb: 22, offsetHz: 0);
        signal.Silence(0.01);
        signal.Burst([AcarsFrame(".N810AN", "H1", '3', "D31C", "AA0049", "LAST PART")]);
        signal.Silence(0.02);

        var m = Assert.Single(Decode(signal.Samples()));

        Assert.Equal("last only, earlier missing", Field(m, "Blocks"));
    }

    [Fact]
    public void Channels_share_unfinished_messages_but_trial_decodes_do_not()
    {
        var mode = new Vdl2DecoderMode();
        var first = new SignalBuilder(seed: 7, snrDb: 22, offsetHz: 0);
        first.Silence(0.01);
        first.Burst([AcarsFrame(".N12345", "H1", '1', "M07A", "AB1234", "ONE/", final: false)]);
        first.Silence(0.02);
        var last = new SignalBuilder(seed: 8, snrDb: 22, offsetHz: 0);
        last.Silence(0.01);
        last.Burst([AcarsFrame(".N12345", "H1", '2', "M07B", "AB1234", "TWO")]);
        last.Silence(0.02);

        // A trial decode hears the first block: the live channel does not get it.
        Decode(first.Samples(), mode, probe: true);
        Assert.Equal("last only, earlier missing", Field(Assert.Single(Decode(last.Samples(), mode)), "Blocks"));

        // One channel hears the first block, another the last: joined.
        Decode(first.Samples(), mode);
        var joined = Assert.Single(Decode(last.Samples(), mode, frequencyHz: 136_825_000));
        Assert.Equal("ONE/TWO", Field(joined, "Text"));
    }

    /// <summary>One ACARS downlink burst from aircraft ABCDEF, between short silences.</summary>
    internal static float[] AcarsBurst(int seed, string registration, string flight)
    {
        var signal = new SignalBuilder(seed, snrDb: 22, offsetHz: 0);
        signal.Silence(0.01);
        signal.Burst([AcarsFrame(registration, "5D", '1', "M01A", flight, "KDFWA046")]);
        signal.Silence(0.02);
        return signal.Samples();
    }

    private static string? Field(DecodedMessage m, string key) => m.Fields.FirstOrDefault(f => f.Key == key).Value;

    internal static List<DecodedMessage> Decode(float[] iq, Vdl2DecoderMode? mode = null, bool probe = false, double frequencyHz = 136_975_000)
    {
        var messages = new List<DecodedMessage>();
        var decoder = new Vdl2ChannelDecoder(new ChannelContext(frequencyHz, ChannelRate, "test", e =>
        {
            if (e is DecodedMessage m)
            {
                messages.Add(m);
            }
        }, probe), mode);
        for (var at = 0; at < iq.Length; at += 2 * 1_000)
        {
            var n = Math.Min(2 * 1_000, iq.Length - at);
            decoder.Process(iq.AsSpan(at, n), Start + TimeSpan.FromSeconds(at / 2 / ChannelRate));
        }

        decoder.Flush();
        return messages;
    }

    private static byte[] AcarsFrame(string registration, string label, char block, string number, string flight, string text, bool final = true)
    {
        var body = new List<byte> { (byte)'2' };
        body.AddRange(Encoding.ASCII.GetBytes(registration.PadLeft(7, '.')));
        body.Add(0x15); // NAK
        body.AddRange(Encoding.ASCII.GetBytes(label));
        body.Add((byte)block);
        body.Add(0x02);
        body.AddRange(Encoding.ASCII.GetBytes(number + flight + text));
        body.Add(final ? (byte)0x03 : (byte)0x17); // ETX, or ETB when more blocks follow
        var bcs = Kermit(body.ToArray());
        byte[] info = [0xFF, 0xFF, 0x01, .. body, (byte)(bcs & 0xFF), (byte)(bcs >> 8), 0x7F];
        return Frame(new Vdl2Address(5, 0x27AC65), new Vdl2Address(1, 0xABCDEF), 0x88, info);
    }

    private static byte[] Frame(Vdl2Address destination, Vdl2Address source, byte control, byte[] info) =>
        [.. AvlcFrame.WriteAddress(destination, false, last: false), .. AvlcFrame.WriteAddress(source, false, last: true), control, .. info];

    private static ushort Kermit(byte[] b)
    {
        var crc = 0;
        foreach (var x in b)
        {
            crc ^= x;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0x8408 : crc >> 1;
            }
        }

        return (ushort)crc;
    }

    /// <summary>A VDL2 transmitter at 105 kHz (10 samples a symbol), resampled to the channel rate, with noise.
    /// <c>wander</c> is the transmitter's random phase drift, radians rms a symbol.</summary>
    private sealed class SignalBuilder(int seed, double snrDb, double offsetHz, double wander = 0)
    {
        private const int Sps = Vdl2Receiver.Sps;
        private const int Span = 6;
        private readonly List<Complex> _work = [];
        private readonly Random _random = new(seed);
        private readonly double[] _pulse = RaisedCosine(0.6);
        private double _phase;

        public void Silence(double seconds) => _work.AddRange(new Complex[(int)(seconds * Vdl2Receiver.WorkRate)]);

        public void Burst(byte[][] frames)
        {
            var hdlc = new List<byte>();
            foreach (var f in frames)
            {
                var bits = Hdlc.Encode(f);
                hdlc.AddRange(hdlc.Count == 0 ? bits : bits.Skip(8)); // frames share flags
            }

            var data = Vdl2Coding.ToOctets(hdlc.ToArray());
            var sent = Vdl2Coding.Protect(data);
            var line = new List<byte>(Vdl2Coding.WriteHeader(hdlc.Count));
            line.AddRange(Vdl2Coding.ToBits(sent));
            var scrambled = line.ToArray();
            Vdl2Coding.Scramble(scrambled);
            var padded = scrambled.Concat(new byte[(3 - (scrambled.Length % 3)) % 3]).ToArray();

            var steps = new List<int>();
            steps.AddRange(new int[5]);                    // ramp-up
            steps.AddRange(Vdl2Receiver.TrainingSteps);
            for (var i = 0; i < padded.Length; i += 3)
            {
                steps.Add(Array.IndexOf(Vdl2Receiver.Gray, (padded[i] << 2) | (padded[i + 1] << 1) | padded[i + 2]));
            }

            steps.AddRange(new int[3]);                    // ramp-down

            var start = _work.Count;
            _work.AddRange(new Complex[(steps.Count + (2 * Span)) * Sps]);
            for (var s = 0; s < steps.Count; s++)
            {
                _phase += steps[s] * Math.PI / 4;
                if (wander > 0)
                {
                    _phase += wander * Gaussian();
                }

                var symbol = Complex.FromPolarCoordinates(1, _phase);
                var centre = start + ((s + Span) * Sps);
                for (var j = 0; j < _pulse.Length; j++)
                {
                    _work[centre - (Span * Sps) + j] += symbol * _pulse[j];
                }
            }
        }

        public float[] Samples()
        {
            var work = new float[_work.Count * 2];
            for (var i = 0; i < _work.Count; i++)
            {
                work[2 * i] = (float)_work[i].Real;
                work[(2 * i) + 1] = (float)_work[i].Imaginary;
            }

            var resampler = new RationalResampler(16, 35, Vdl2Receiver.WorkRate, 9_000);
            var iq = resampler.Process(work);

            // Signal power is about 1 over the whole channel; noise across the 48 kHz.
            var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) / 2 * (ChannelRate / (Vdl2Receiver.SymbolRate * 1.6)));
            for (var n = 0; n < iq.Length / 2; n++)
            {
                var rot = Complex.FromPolarCoordinates(1, 2 * Math.PI * offsetHz * n / ChannelRate);
                var z = new Complex(iq[2 * n], iq[(2 * n) + 1]) * rot;
                iq[2 * n] = (float)(z.Real + (sigma * Gaussian()));
                iq[(2 * n) + 1] = (float)(z.Imaginary + (sigma * Gaussian()));
            }

            return iq;
        }

        private double Gaussian() =>
            Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble());

        private static double[] RaisedCosine(double alpha)
        {
            var h = new double[(2 * Span * Sps) + 1];
            for (var i = 0; i < h.Length; i++)
            {
                var t = (i - (Span * Sps)) / (double)Sps;
                var sinc = t == 0 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
                var d = 1 - Math.Pow(2 * alpha * t, 2);
                h[i] = Math.Abs(d) < 1e-9 ? Math.PI / 4 * sinc : sinc * Math.Cos(Math.PI * alpha * t) / d;
            }

            return h;
        }
    }
}
