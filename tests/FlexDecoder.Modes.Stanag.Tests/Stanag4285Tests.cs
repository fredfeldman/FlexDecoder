using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Stanag.Tests;

public class Stanag4285Tests
{
    private const string Text = "NATO HF TRIAL MESSAGE 0123456789 THE QUICK BROWN FOX JUMPS OVER THE LAZY DOG. ";

    [Fact]
    public void Sync_is_a_31_symbol_m_sequence_repeated()
    {
        var sync = Stanag4285.Sync;
        Assert.Equal(80, sync.Count);
        Assert.Equal(0, sync[0]); // the start value's x0
        for (var i = 0; i + 31 < 80; i++)
        {
            Assert.Equal(sync[i], sync[i + 31]);
        }

        Assert.Equal(16, sync.Take(31).Count(b => b == 1)); // an m-sequence: 16 ones, 15 zeros
    }

    [Fact]
    public void Scrambling_sequence_is_176_eight_phase_symbols_starting_from_all_ones()
    {
        var s = Stanag4285.Scrambling;
        Assert.Equal(176, s.Count);
        Assert.Equal(7, s[0]);
        Assert.All(s, v => Assert.InRange(v, 0, 7));
        Assert.Equal(ScramblerVariant.Standard, ScramblerVariant.All[0]);
        Assert.Equal(ScramblerVariant.All.Count, ScramblerVariant.All.Select(Stanag4285.ScramblingSymbols).Select(x => string.Join(",", x)).Distinct().Count());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Gray_mapping_round_trips(int bits)
    {
        var demap = Stanag4285.Demap(bits);
        for (var v = 0; v < 1 << bits; v++)
        {
            var group = Enumerable.Range(0, bits).Select(k => (byte)((v >> (bits - 1 - k)) & 1)).ToArray();
            var symbol = Stanag4285.Map(group);
            Assert.Equal(group.Select(b => (int)b), demap[symbol]);
        }
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(2400, true)]
    public void Deinterleaver_undoes_the_interleaver(int rate, bool longInterleaver)
    {
        var mode = new Stanag4285Mode(rate, true, longInterleaver);
        var interleaver = new Stanag4285Interleaver(mode);
        var deinterleaver = new Stanag4285Deinterleaver(mode);
        var random = new Random(1);
        var sent = new List<byte>();
        var received = new List<float>();
        var cycles = (31 * mode.InterleaverIncrement) + 20;
        for (var c = 0; c < cycles; c++)
        {
            var input = Enumerable.Range(0, 32).Select(_ => (byte)random.Next(2)).ToArray();
            sent.AddRange(input);
            var output = interleaver.Cycle(input).Select(b => b == 0 ? 1f : -1f).ToArray();
            received.AddRange(deinterleaver.Cycle(output));
        }

        var delay = 31 * mode.InterleaverIncrement * 32;
        for (var i = delay; i < received.Count; i++)
        {
            var r = received[i];
            if (r != 0) // punctured chips are erased
            {
                Assert.Equal(sent[i - delay], r > 0 ? 0 : 1);
            }
        }
    }

    public static TheoryData<int, bool> CodedModes => new()
    {
        { 75, false }, { 150, false }, { 300, false }, { 600, false }, { 1200, false }, { 2400, false },
        { 600, true }, { 2400, true },
    };

    [Theory]
    [MemberData(nameof(CodedModes))]
    public void Decodes_a_clean_message_and_finds_its_rate(int rate, bool longInterleaver)
    {
        var mode = new Stanag4285Mode(rate, true, longInterleaver);
        var message = Text + Text;
        var result = Run(mode, message, HfChannelProfile.Awgn, snrDb: 30, offsetHz: 0, seed: rate);
        Assert.Contains(result, m => m.Summary == $"Rate found: {mode}" || m.Summary.StartsWith($"Rate found: {mode},", StringComparison.Ordinal));
        var decoded = Assert.Single(result, m => m.Raw is not null && m.Fields.Any(f => f.Key == "Ended"));
        Assert.Equal(message, decoded.Raw);
        Assert.Contains(decoded.Fields, f => f is { Key: "Ended", Value: "EOM" });
    }

    [Theory]
    [InlineData(600, 70.0)]
    [InlineData(2400, -55.0)]
    public void Decodes_with_noise_and_a_carrier_offset(int rate, double offsetHz)
    {
        var mode = new Stanag4285Mode(rate, true, false);
        var snr = rate == 2400 ? 18 : 3;
        var result = Run(mode, Text + Text + Text, HfChannelProfile.Awgn, snr, offsetHz, seed: 7);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        Assert.Equal(Text + Text + Text, decoded.Raw);
    }

    [Fact]
    public void Decodes_600_bps_through_moderate_fading()
    {
        var mode = new Stanag4285Mode(600, true, false);
        var message = string.Concat(Enumerable.Repeat(Text, 6));
        var result = Run(mode, message, HfChannelProfile.Moderate, snrDb: 15, offsetHz: 20, seed: 3);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        var text = decoded.Raw!;
        var same = text.Zip(message).Count(p => p.First == p.Second);
        Assert.True(same >= 0.95 * message.Length, $"{same} of {message.Length} characters right: {text}");
    }

    [Fact]
    public void Reports_encrypted_data_as_its_size()
    {
        var mode = new Stanag4285Mode(1200, true, false);
        var random = new Random(9);
        var bits = Enumerable.Range(0, 4000).Select(_ => (byte)random.Next(2)).ToArray();
        var iq = Stanag4285Encoder.Transmit(mode, bits, Stanag4285Receiver.Rate);
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 30, 0, 1), Stanag4285Receiver.Rate);
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        Assert.Contains("500 bytes, no readable text", decoded.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1200, false)]
    [InlineData(300, false)]
    [InlineData(2400, false)]
    public void Finds_the_rate_when_joining_mid_message(int rate, bool longInterleaver)
    {
        var mode = new Stanag4285Mode(rate, true, longInterleaver);
        var random = new Random(rate);
        var bits = Enumerable.Range(0, rate * 12).Select(_ => (byte)random.Next(2)).ToArray(); // 12 s of encrypted-like data
        var iq = Stanag4285Encoder.Transmit(mode, bits, Stanag4285Receiver.Rate);
        iq = iq[(2 * (int)(3.3 * Stanag4285Receiver.Rate))..]; // tuned in 3.3 s late: no SOM
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 12, 25, rate), Stanag4285Receiver.Rate);
        var found = Assert.Single(result, m => m.Summary.StartsWith("Rate found:", StringComparison.Ordinal));
        Assert.StartsWith($"Rate found: {mode},", found.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Reads_uncoded_text_once_no_coded_rate_fits()
    {
        var mode = new Stanag4285Mode(2400, Coded: false);
        var message = string.Concat(Enumerable.Repeat(Text, 80)); // 6.4 kchar: 21 s at 2400 bit/s
        var result = Run(mode, message, HfChannelProfile.Awgn, 30, 0, 2);
        Assert.Contains(result, m => m.Summary.StartsWith("Rate found: 2400 bps uncoded", StringComparison.Ordinal));
        var decoded = Assert.Single(result, m => m.Fields.Any(f => f.Key == "Ended"));
        Assert.Contains(Text + Text, decoded.Raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Channel_at_12_kHz_is_resampled()
    {
        var mode = new Stanag4285Mode(300, true, false);
        var iq = Stanag4285Encoder.Transmit(mode, Stanag4285Encoder.AsciiBits(Text), 12_000);
        var result = Decode(Channel(iq, HfChannelProfile.Awgn, 20, 30, 4, rate: 12_000), 12_000);
        Assert.Contains(result, m => m.Raw == Text);
    }

    [Fact]
    public void Noise_alone_finds_nothing()
    {
        var silence = new float[2 * 9600 * 10];
        var noise = HfChannelSimulator.Apply(silence, 9600, HfChannelProfile.Awgn, 1, 0, 0, 0, 0, new Random(5));
        var events = new List<DecodeEvent>();
        using var decoder = new Stanag4285DecoderMode().CreateDecoder(new ChannelContext(6_380_000, 9600, "test", events.Add));
        decoder.Process(noise, DateTimeOffset.UnixEpoch);
        decoder.Flush();
        Assert.Empty(events);
    }

    private static List<DecodedMessage> Run(Stanag4285Mode mode, string message, HfChannelProfile profile, double snrDb, double offsetHz, int seed)
    {
        var iq = Stanag4285Encoder.Transmit(mode, Stanag4285Encoder.AsciiBits(message), Stanag4285Receiver.Rate);
        return Decode(Channel(iq, profile, snrDb, offsetHz, seed), Stanag4285Receiver.Rate);
    }

    private static float[] Channel(float[] iq, HfChannelProfile profile, double snrDb, double offsetHz, int seed, double rate = Stanag4285Receiver.Rate)
    {
        var lead = (int)(0.37 * rate);
        return HfChannelSimulator.Apply(iq, rate, profile, HfChannelSimulator.MeanPower(iq), snrDb, offsetHz, lead, (int)(0.5 * rate), new Random(seed));
    }

    private static List<DecodedMessage> Decode(float[] iq, double rate)
    {
        var events = new List<DecodeEvent>();
        using var decoder = new Stanag4285DecoderMode().CreateDecoder(new ChannelContext(6_380_000, rate, "test", events.Add));
        var block = 2 * (int)(rate / 10);
        for (var i = 0; i < iq.Length; i += block)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block, iq.Length - i)), DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return [.. events.OfType<DecodedMessage>()];
    }
}
