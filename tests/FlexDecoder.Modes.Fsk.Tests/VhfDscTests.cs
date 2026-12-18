using FlexDecoder.Core.Decoding;
using FlexDecoder.Modes.Fsk;
using FlexDecoder.Modes.Fsk.Dsc;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class VhfDscTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth: about what an FM call with ±3 kHz deviation occupies.</summary>
    private const double NoiseBandwidthHz = 12_500;

    /// <summary>Routine individual call from 235012345 to 211987650: telephony on channel 72.</summary>
    internal static readonly int[] Routine = [120, 21, 19, 87, 65, 0, 100, 23, 50, 12, 34, 50, 100, 126, 90, 0, 72, 90, 0, 72, 117];

    /// <summary>All-ships safety call from coast station 002320011.</summary>
    internal static readonly int[] AllShips = [116, 108, 0, 23, 20, 1, 10, 100, 126, 126, 126, 126, 126, 126, 126, 127];

    /// <summary>The I/Q of calls separated by gaps, with noise at <paramref name="snrDb"/> C/N in 12.5 kHz.</summary>
    internal static float[] Air(IEnumerable<int[]> calls, double? snrDb = null, double carrierHz = 0, bool preEmphasis = true,
        DscBitOrder? order = null, int seed = 1, double gapSeconds = 0.3, double deviationHz = 3000)
    {
        var gap = new float[(int)(gapSeconds * Rate) * 2];
        var iq = new List<float>(gap);
        foreach (var call in calls)
        {
            iq.AddRange(VhfDscEncoder.Encode(call, Rate, order, deviationHz, carrierHz, preEmphasis));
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

    private static double Gaussian(Random r) =>
        Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    internal static List<DscFrame> Receive(float[] iq, VhfDscReceiver? receiver = null)
    {
        receiver ??= new VhfDscReceiver(Rate);
        var frames = new List<DscFrame>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), frames);
        }

        receiver.Flush(frames);
        return frames;
    }

    [Fact]
    public void Routine_call_is_decoded_once()
    {
        var frame = Assert.Single(Receive(Air([Routine])));
        Assert.True(frame.EccOk);
        Assert.Equal(0, frame.Errors);
        Assert.Equal(DscBitOrder.Standard, frame.Order);

        var call = DscParser.Parse(frame)!;
        Assert.Equal("235012345", call.From);
        Assert.Equal("211987650", call.To);
        Assert.Equal("Routine individual from 235012345 (United Kingdom) to 211987650 (Germany): F3E/G3E all modes telephony, RX VHF ch 72 / TX VHF ch 72", call.Summary);
    }

    [Fact]
    public void Distress_alert_carries_its_position()
    {
        var call = DscParser.Parse(Assert.Single(Receive(Air([DscTests.Distress], snrDb: 15))))!;
        Assert.True(call.IsDistress);
        Assert.True(call.EccOk);
        Assert.Equal(25.5, call.Position!.Latitude, 6);
        Assert.Equal(-80.25, call.Position.Longitude, 6);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2500, true)]
    [InlineData(-2500, true)]
    [InlineData(0, false)]
    public void Carrier_offset_and_missing_pre_emphasis_are_tolerated(double carrierHz, bool preEmphasis)
    {
        var frames = Receive(Air([Routine, AllShips, DscTests.Distress], snrDb: 15, carrierHz: carrierHz, preEmphasis: preEmphasis));
        Assert.Equal(3, frames.Count(f => f.EccOk));
    }

    [Theory]
    [InlineData(4500, 1500)]
    [InlineData(1500, -1500)]
    public void Wide_and_narrow_deviation_decode(double deviationHz, double carrierHz)
    {
        var frames = Receive(Air([Routine, AllShips, DscTests.Distress], snrDb: 15, carrierHz: carrierHz, deviationHz: deviationHz));
        Assert.Equal(3, frames.Count(f => f.EccOk));
    }

    [Fact]
    public void Calls_back_to_back_are_kept_apart()
    {
        var frames = Receive(Air(Enumerable.Repeat(AllShips, 10), gapSeconds: 0.05));
        Assert.Equal(10, frames.Count(f => f.EccOk));
    }

    [Fact]
    public void Ten_percent_of_frames_are_lost_at_most_at_12_dB()
    {
        var calls = Enumerable.Range(0, 30).Select(i => i % 2 == 0 ? Routine : AllShips).ToList();
        var frames = Receive(Air(calls, snrDb: 12, seed: 7));
        Assert.True(frames.Count(f => f.EccOk) >= 27, $"{frames.Count(f => f.EccOk)} of 30");
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var silence = new float[(int)(30 * Rate) * 2];
        var random = new Random(3);
        for (var i = 0; i < silence.Length; i++)
        {
            silence[i] = (float)(0.3 * Gaussian(random));
        }

        Assert.Empty(Receive(silence));
    }

    [Fact]
    public void Atis_identity_is_read()
    {
        int[] atis = [121, 92, 11, 23, 45, 67, 127];
        var call = DscParser.Parse(Assert.Single(Receive(Air([atis]))))!;
        Assert.Equal("9211234567", call.From);
        Assert.Equal("ATIS 9211234567", call.Summary);
    }

    [Fact]
    public void Plug_in_emits_calls_as_vhf_dsc()
    {
        var mode = new VhfDscDecoderMode();
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(156_525_000, Rate, "test", e => { if (e is DecodedMessage m) { messages.Add(m); } });
        using var decoder = mode.CreateDecoder(context);
        var iq = Air([Routine, DscTests.Distress], snrDb: 20);
        var start = DateTimeOffset.UnixEpoch;
        for (var i = 0; i < iq.Length; i += 4800)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(4800, iq.Length - i)), start);
        }

        decoder.Flush();
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(VhfDscDecoderMode.ModeId, m.ModeId));
        Assert.StartsWith("DISTRESS from 366123450", messages[1].Summary);
        Assert.True(messages[0].SnrDb > 10, $"SNR {messages[0].SnrDb}");
        Assert.Equal(2, decoder.Stats.Decoded);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        var calls = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? Routine : AllShips).ToList();
        foreach (var snr in new[] { 4.0, 6, 8, 10, 12, 14 })
        {
            var good = Receive(Air(calls, snrDb: snr, carrierHz: 500, seed: (int)snr)).Count(f => f.EccOk);
            output.WriteLine($"{snr,4} dB: {good * 100 / calls.Count,3}%");
        }
    }
}
