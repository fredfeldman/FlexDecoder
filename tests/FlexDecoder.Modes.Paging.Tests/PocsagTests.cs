using System.Numerics;
using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Paging.Tests;

public sealed class PocsagTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth.</summary>
    private const double NoiseBandwidthHz = 12_500;

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private const string LongText = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Sed do eiusmod tempor incididunt ut labore et dolore magna aliqua. Ut enim ad minim veniam, quis nostrud exercitation ullamco laboris nisi.";

    private static float[] Air(IEnumerable<PocsagMessage> pages, int bitRate, double? snrDb = null, int seed = 1, double carrierHz = 0,
        bool inverted = false, double clockErrorPpm = 0, double deviationHz = Pocsag.DeviationHz, double gapSeconds = 0.3)
    {
        var gap = new float[(int)(gapSeconds * Rate) * 2];
        var iq = new List<float>(gap);
        iq.AddRange(PocsagEncoder.Encode(pages, bitRate, Rate, deviationHz, carrierHz, inverted, clockErrorPpm));
        iq.AddRange(gap);
        var result = iq.ToArray();
        if (snrDb is { } snr)
        {
            AddNoise(result, snr, seed);
        }

        return result;
    }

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

    private static List<PocsagPage> Receive(float[] iq, PocsagReceiver? receiver = null)
    {
        receiver ??= new PocsagReceiver(Rate);
        var pages = new List<PocsagPage>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), pages);
        }

        receiver.Flush(pages);
        return pages;
    }

    private static List<DecodedMessage> Decode(float[] iq, PocsagDecoderMode mode, bool probe = false)
    {
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(439_987_500, Rate, "test", e =>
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

    private static string Text(PocsagPage p) => PocsagText.Read(p.Function, p.Words).Text;

    [Fact]
    public void Sync_and_idle_words_are_codewords()
    {
        Assert.Equal(0u, Pocsag.Syndrome(Pocsag.SyncWord));
        Assert.Equal(0u, Pocsag.Syndrome(Pocsag.IdleWord));
        Assert.Equal(0, BitOperations.PopCount(Pocsag.SyncWord) % 2);
        Assert.Equal(0, BitOperations.PopCount(Pocsag.IdleWord) % 2);

        // The idle word is an address codeword (flag 0); the encoder rebuilds both from their information bits.
        Assert.Equal(Pocsag.IdleWord, Pocsag.Codeword(Pocsag.IdleWord >> 11));
        Assert.Equal(Pocsag.SyncWord, Pocsag.Codeword(Pocsag.SyncWord >> 11));
    }

    [Fact]
    public void Up_to_two_errors_are_corrected_and_three_refused()
    {
        var random = new Random(5);
        for (var n = 0; n < 3000; n++)
        {
            var cw = Pocsag.Codeword((uint)random.Next(1 << 21));
            var a = random.Next(32);
            var b = (a + 1 + random.Next(31)) % 32;
            var c = Enumerable.Range(0, 32).Where(x => x != a && x != b).ElementAt(random.Next(30));

            Assert.True(Pocsag.TryCorrect(cw ^ (1u << a), out var one, out var k1));
            Assert.Equal(cw, one);
            Assert.Equal(1, k1);

            Assert.True(Pocsag.TryCorrect(cw ^ (1u << a) ^ (1u << b), out var two, out var k2));
            Assert.Equal(cw, two);
            Assert.Equal(2, k2);

            Assert.False(Pocsag.TryCorrect(cw ^ (1u << a) ^ (1u << b) ^ (1u << c), out _, out _));
        }
    }

    [Fact]
    public void Numeric_and_alphanumeric_text_round_trip()
    {
        Assert.Equal("0123456789 U-()", PocsagText.ReadNumeric([.. PocsagText.Numeric("0123456789 U-()").Select(w => (uint?)w)]));
        Assert.Equal(LongText, PocsagText.ReadAlphanumeric([.. PocsagText.Alphanumeric(LongText).Select(w => (uint?)w)]));

        // Numeric: four bits, the character's bit 1 sent first, five per codeword; "1" is 0001 → sent 1,0,0,0; the space (1100) fill → 0,0,1,1.
        Assert.Equal(0b1000_0011_0011_0011_0011u, PocsagText.Numeric("1")[0]);

        // Alphanumeric: 'A' (1000001) sent bit 1 first → 1,0,0,0,0,0,1.
        Assert.Equal(0b1000001u << 13, PocsagText.Alphanumeric("A")[0]);
    }

    [Fact]
    public void Format_follows_the_function_bits_unless_the_other_reading_is_plainly_right()
    {
        var alpha = PocsagText.Alphanumeric("CALL THE OFFICE 0800");
        var numeric = PocsagText.Numeric("0123 456-789");
        Assert.Equal((PocsagFormat.Alphanumeric, "CALL THE OFFICE 0800"), PocsagText.Read(3, [.. alpha.Select(w => (uint?)w)]));
        Assert.Equal((PocsagFormat.Numeric, "0123 456-789"), PocsagText.Read(0, [.. numeric.Select(w => (uint?)w)]));
        Assert.Equal(PocsagFormat.Alphanumeric, PocsagText.Read(0, [.. alpha.Select(w => (uint?)w)]).Format);
        Assert.Equal(PocsagFormat.Numeric, PocsagText.Read(3, [.. numeric.Select(w => (uint?)w)]).Format);
        Assert.Equal(PocsagFormat.ToneOnly, PocsagText.Read(1, []).Format);
    }

    [Fact]
    public void Addresses_go_in_their_frames_and_batches_are_full()
    {
        var words = PocsagEncoder.Codewords([PocsagMessage.Numeric(1234565, "112"), PocsagMessage.Tone(8)]);
        Assert.Equal(0, words.Count % 16);
        var a = words.IndexOf(Pocsag.AddressWord(1234565, 0));
        Assert.Equal(1234565 & 7, (a % 16) / 2);
        Assert.Contains(Pocsag.AddressWord(8, 1), words);
    }

    [Theory]
    [InlineData(512, false)]
    [InlineData(512, true)]
    [InlineData(1200, false)]
    [InlineData(1200, true)]
    [InlineData(2400, false)]
    [InlineData(2400, true)]
    public void Every_rate_in_both_senses(int bitRate, bool inverted)
    {
        PocsagMessage[] pages = [PocsagMessage.Alphanumeric(2_000_001, "Test page " + bitRate), PocsagMessage.Numeric(123_456, "555-0123"), PocsagMessage.Tone(77, 2)];
        var got = Receive(Air(pages, bitRate, snrDb: 20, inverted: inverted, carrierHz: 500));
        Assert.Equal(3, got.Count);
        Assert.All(got, p => Assert.Equal(bitRate, p.BitRate));
        Assert.All(got, p => Assert.Equal(inverted, p.Inverted));
        Assert.Equal((2_000_001, 3, "Test page " + bitRate), (got[0].Capcode, got[0].Function, Text(got[0])));
        Assert.Equal((123_456, 0, "555-0123"), (got[1].Capcode, got[1].Function, Text(got[1])));
        Assert.Equal((77, 2, 0), (got[2].Capcode, got[2].Function, got[2].Words.Count));
    }

    [Theory]
    [InlineData(-3000)]
    [InlineData(3000)]
    public void Tuning_error(double carrierHz)
    {
        var got = Receive(Air([PocsagMessage.Alphanumeric(42, "Tuning")], 1200, snrDb: 20, carrierHz: carrierHz));
        Assert.Equal("Tuning", Text(Assert.Single(got)));
    }

    [Fact]
    public void Narrowband_deviation()
    {
        var got = Receive(Air([PocsagMessage.Alphanumeric(42, "Narrow")], 2400, snrDb: 20, deviationHz: 2500));
        Assert.Equal("Narrow", Text(Assert.Single(got)));
    }

    [Theory]
    [InlineData(512, -100)]
    [InlineData(512, 100)]
    [InlineData(2400, -100)]
    [InlineData(2400, 100)]
    public void Long_page_across_batches_with_a_clock_error(int bitRate, double ppm)
    {
        // 205 characters, 72 codewords: about five batches.
        var got = Receive(Air([PocsagMessage.Alphanumeric(1_500_000, LongText)], bitRate, snrDb: 18, clockErrorPpm: ppm));
        var p = Assert.Single(got);
        Assert.Equal(LongText, Text(p));
        Assert.Equal(0, p.BadWords);
    }

    [Fact]
    public void Errors_are_corrected()
    {
        // At 2 dB codewords take bit errors; the pages still read right.
        var pages = Enumerable.Range(0, 20).Select(i => PocsagMessage.Alphanumeric(1000 + i, $"Page number {i}")).ToList();
        var got = Receive(Air(pages, 1200, snrDb: 2, seed: 3));
        output.WriteLine($"{got.Count} pages, {got.Sum(p => p.CorrectedBits)} bits corrected");
        Assert.True(got.Count >= 18);
        Assert.All(got, p => Assert.Equal($"Page number {p.Capcode - 1000}", Text(p)));
        Assert.All(got, p => Assert.Equal(0, p.BadWords));
        Assert.True(got.Sum(p => p.CorrectedBits) > 0);
    }

    [Fact]
    public void Noise_alone_gives_nothing()
    {
        var iq = new float[(int)(60 * Rate) * 2];
        AddNoise(iq, 0, 9);
        var receiver = new PocsagReceiver(Rate);
        Assert.Empty(Receive(iq, receiver));
        Assert.False(receiver.Busy);
    }

    [Fact]
    public void Ninety_percent_at_five_db()
    {
        var pages = Enumerable.Range(0, 30).Select(i => PocsagMessage.Alphanumeric(5000 + (8 * i), $"Weak page {i:00}")).ToList();
        var got = 0;
        foreach (var rate in Pocsag.BitRates)
        {
            for (var i = 0; i < pages.Count; i += 3)
            {
                got += Receive(Air(pages.Skip(i).Take(3), rate, snrDb: 5, seed: i + rate, carrierHz: 500)).Count(p => p.BadWords == 0 && Text(p).StartsWith("Weak page", StringComparison.Ordinal));
            }
        }

        output.WriteLine($"{got} of {3 * pages.Count}");
        Assert.True(got >= 0.9 * 3 * pages.Count);
    }

    [Fact]
    public void Plug_in_shows_pages_once_with_snr()
    {
        var mode = new PocsagDecoderMode();
        var receptions = new List<PocsagReception>();
        mode.PageDecoded += (_, r) => receptions.Add(r);
        var page = PocsagMessage.Alphanumeric(208_000, "DAPNET test message");
        var iq = Air([page], 1200, snrDb: 20).Concat(Air([page], 1200, snrDb: 20, seed: 2)).ToArray();

        var m = Assert.Single(Decode(iq, mode));
        Assert.Equal("pocsag", m.ModeId);
        Assert.Equal("208000 D DAPNET test message", m.Summary);
        Assert.Contains(m.Fields, f => f.Key == "Format" && f.Value == "Alphanumeric");
        Assert.Contains(m.Fields, f => f.Key == "Rate" && f.Value == "1200 bit/s");
        Assert.InRange(m.SnrDb ?? 0, 17, 23);
        Assert.Single(receptions);

        // A trial decode has its own repeat memory and raises nothing.
        Assert.Single(Decode(Air([page], 1200, snrDb: 20), mode, probe: true));
        Assert.Single(receptions);
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void Auto_channels_are_off_until_switched_on()
    {
        var settings = new Settings();
        settings.Current.Region = RadioRegion.All;
        var mode = new PocsagDecoderMode(settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.Empty(mode.AutoChannelFrequencies);

        settings.Current.Pocsag.Enabled = true;
        Assert.Contains(439_987_500.0, mode.AutoChannelFrequencies);
        Assert.Contains(466_075_000.0, mode.AutoChannelFrequencies);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        var pages = Enumerable.Range(0, 30).Select(i => PocsagMessage.Alphanumeric(5000 + (8 * i), $"Weak page {i:00}")).ToList();
        foreach (var rate in Pocsag.BitRates)
        {
            foreach (var snr in new[] { -4.0, -2, 0, 2, 4, 6, 8, 10, 12, 14 })
            {
                var got = 0;
                for (var i = 0; i < pages.Count; i += 3)
                {
                    got += Receive(Air(pages.Skip(i).Take(3), rate, snrDb: snr, seed: i + (int)snr, carrierHz: 500)).Count(p => p.BadWords == 0 && Text(p).StartsWith("Weak page", StringComparison.Ordinal));
                }

                output.WriteLine($"{rate,5} bit/s {snr,4} dB: {got * 100 / pages.Count,3}%");
            }
        }
    }
}
