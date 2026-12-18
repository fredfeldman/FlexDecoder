using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Model;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Fsk.Same;
using Xunit.Abstractions;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class SameTests(ITestOutputHelper output)
{
    private const double Rate = 24_000;

    /// <summary>C/N is given in this bandwidth.</summary>
    private const double NoiseBandwidthHz = 12_500;

    private static readonly DateTimeOffset Start = new(2026, 12, 15, 15, 31, 0, TimeSpan.Zero);

    /// <summary>A tornado warning for two Texas counties, issued 15 December (day 349) at 15:30 UTC for 45 minutes.</summary>
    private const string Tornado = "ZCZC-WXR-TOR-048029-148091+0045-3491530-KEWX/NWS-";

    private const string Test = "ZCZC-WXR-RWT-020000-020173-020015+0030-3491600-KICT/NWS-";

    private static float[] Air(string header, double? snrDb = null, int seed = 1, double carrierHz = 0, double deviationHz = 3000,
        double clockErrorPpm = 0, double toneSeconds = 2, double messageSeconds = 2, bool endOfMessage = true, int bursts = 3)
    {
        var audio = new List<float>(new float[(int)(0.5 * Rate)]);
        audio.AddRange(SameEncoder.Audio(header, Rate, toneSeconds, messageSeconds, endOfMessage, clockErrorPpm, bursts));
        audio.AddRange(new float[(int)(3 * Rate)]);
        var iq = SameEncoder.Fm([.. audio], Rate, deviationHz, carrierHz);
        if (snrDb is { } snr)
        {
            AddNoise(iq, snr, seed);
        }

        return iq;
    }

    private static void AddNoise(float[] iq, double snrDb, int seed)
    {
        var random = new Random(seed);
        var sigma = Math.Sqrt(Math.Pow(10, -snrDb / 10) * Rate / NoiseBandwidthHz / 2);
        for (var i = 0; i < iq.Length; i++)
        {
            iq[i] += (float)(sigma * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        }
    }

    private static List<SameEvent> Receive(float[] iq, SameReceiver? receiver = null)
    {
        receiver ??= new SameReceiver(Rate);
        var events = new List<SameEvent>();
        for (var i = 0; i < iq.Length; i += 2400)
        {
            receiver.Process(iq.AsSpan(i, Math.Min(2400, iq.Length - i)), events);
        }

        receiver.Flush(events);
        return events;
    }

    private static List<DecodedMessage> Decode(float[] iq, SameDecoderMode mode, bool probe = false)
    {
        var messages = new List<DecodedMessage>();
        var context = new ChannelContext(162_400_000, Rate, "test", e =>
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
    public void Header_fields()
    {
        var h = SameHeader.Parse(Tornado)!;
        Assert.Equal(("WXR", "National Weather Service"), (h.Originator, h.OriginatorName));
        Assert.Equal(("TOR", "Tornado Warning"), (h.Event, h.EventName));
        Assert.Equal(2, h.Locations.Count);
        Assert.Equal("Texas, county 029", h.Locations[0].Describe());
        Assert.Equal("Texas, county 091, northwest part", h.Locations[1].Describe());
        Assert.Equal(TimeSpan.FromMinutes(45), h.Purge);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 15, 30, 0, TimeSpan.Zero), h.Issued(Start));
        Assert.Equal("KEWX/NWS", h.Station);

        // Issued late in December, heard in January.
        Assert.Equal(2025, h.Issued(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero)).Year);

        var whole = SameHeader.Parse("ZCZC-CIV-CAE-040000+9930-0010000-WABC/FM -")!;
        Assert.Equal("Oklahoma (whole state)", whole.Locations[0].Describe());
        Assert.Equal(new TimeSpan(99, 30, 0), whole.Purge);
        Assert.Equal("Child Abduction Emergency", whole.EventName);
    }

    [Theory]
    [InlineData("ZCZC-WXR-TOR-048029+0045-3491530-KEWX/NWS")]
    [InlineData("ZCZC-WXR-TOR-04802+0045-3491530-KEWX/NWS-")]
    [InlineData("ZCZC-WXR-TOR-048029+0045-3492530-KEWX/NWS-")]
    [InlineData("ZCZC-WXR-TOR-048029+0045-3491530-KEWX-NWS-")]
    [InlineData("ZCZC-wxr-TOR-048029+0045-3491530-KEWX/NWS-")]
    public void Malformed_headers_are_refused(string text) => Assert.Null(SameHeader.Parse(text));

    [Fact]
    public void Unlisted_events_are_named_by_their_last_letter()
    {
        Assert.Equal("Unlisted warning", SameCodes.EventName("ZZW"));
        Assert.Equal("Snow Squall Warning", SameCodes.EventName("SQW"));
        Assert.Equal("area 57", SameCodes.StateName(57));
    }

    [Fact]
    public void Preamble_and_characters_go_least_significant_bit_first()
    {
        var bits = SameEncoder.Bits("Z");
        Assert.Equal(new[] { true, true, false, true, false, true, false, true }, bits.Take(8));
        Assert.Equal(16 * 8 + 8, bits.Count);

        // 'Z' = 0x5A = 01011010 → 0,1,0,1,1,0,1,0.
        Assert.Equal(new[] { false, true, false, true, true, false, true, false }, bits.Skip(128));
    }

    [Fact]
    public void The_vote_puts_right_a_character_wrong_in_one_copy()
    {
        var a = Tornado.Replace("TOR", "TQR");
        var b = Tornado.Replace("KEWX", "KEVX");
        var voted = SameReceiver.Vote([a, b, Tornado], out var corrected);
        Assert.Equal(Tornado, voted);
        Assert.Equal(2, corrected);
    }

    [Fact]
    public void A_whole_message_gives_one_alert_and_one_end()
    {
        var events = Receive(Air(Tornado, snrDb: 25, toneSeconds: 8, messageSeconds: 5));
        Assert.Equal(2, events.Count);
        Assert.Equal(Tornado, events[0].Header!.Text);
        Assert.Equal(3, events[0].Bursts);
        Assert.True(events[1].EndOfMessage);
        Assert.Equal(3, events[1].Bursts);
    }

    [Theory]
    [InlineData(-2500, 3000, 0)]
    [InlineData(2500, 3000, 0)]
    [InlineData(0, 1500, 0)]
    [InlineData(0, 5000, 0)]
    [InlineData(0, 3000, -300)]
    [InlineData(0, 3000, 300)]
    public void Tuning_deviation_and_clock(double carrierHz, double deviationHz, double ppm)
    {
        var events = Receive(Air(Test, snrDb: 20, carrierHz: carrierHz, deviationHz: deviationHz, clockErrorPpm: ppm));
        Assert.Equal(Test, events.Single(e => !e.EndOfMessage).Header!.Text);
    }

    [Fact]
    public void Thirty_one_areas()
    {
        var header = SameHeader.Format("WXR", "SVR", Enumerable.Range(1, 31).Select(c => $"0{48:00}{c * 2 + 1:000}"), TimeSpan.FromHours(1), 349, 15, 30, "KFWD/NWS");
        Assert.Equal(SameSignal.MaxHeaderLength, header.Length);
        var e = Receive(Air(header, snrDb: 20, endOfMessage: false)).Single();
        Assert.Equal(31, e.Header!.Locations.Count);
    }

    [Fact]
    public void One_copy_is_enough()
    {
        var e = Receive(Air(Test, snrDb: 20, bursts: 1, endOfMessage: false)).Single();
        Assert.Equal(1, e.Bursts);
        Assert.Equal(Test, e.Header!.Text);
    }

    [Fact]
    public void Voice_and_noise_alone_give_nothing()
    {
        var voice = SameEncoder.Fm(SameEncoder.Audio(Tornado, Rate, toneSeconds: 10, messageSeconds: 60, endOfMessage: false, bursts: 0), Rate);
        AddNoise(voice, 15, 3);
        Assert.Empty(Receive(voice));

        var noise = new float[(int)(60 * Rate) * 2];
        AddNoise(noise, 0, 4);
        Assert.Empty(Receive(noise));
    }

    [Fact]
    public void Ninety_percent_at_six_db()
    {
        var got = Enumerable.Range(0, 20).Count(seed => Receive(Air(Tornado, snrDb: 6, seed: seed, carrierHz: 500, toneSeconds: 0, messageSeconds: 0, endOfMessage: false))
            .Any(e => e.Header?.Text == Tornado));
        output.WriteLine($"{got} of 20");
        Assert.True(got >= 18);
    }

    [Fact]
    public void Plug_in_message()
    {
        var mode = new SameDecoderMode();
        var heard = new List<SameReception>();
        mode.AlertDecoded += (_, r) => heard.Add(r);
        var messages = Decode(Air(Tornado, snrDb: 20), mode);
        Assert.Equal(2, messages.Count);
        var m = messages[0];
        Assert.Equal("same", m.ModeId);
        Assert.Equal("Tornado Warning (TOR), 2 areas in Texas, until 16:15 UTC, KEWX/NWS", m.Summary);
        Assert.Contains(m.Fields, f => f.Key == "Issued" && f.Value == "2026-12-15 15:30 UTC");
        Assert.Contains(m.Fields, f => f.Key == "Valid for" && f.Value == "45 min");
        Assert.Contains(m.Fields, f => f.Key == "Copies" && f.Value == "3 of 3");
        Assert.InRange(m.SnrDb ?? 0, 17, 23);
        Assert.Equal("End of message", messages[1].Summary);
        Assert.Equal(2, heard.Count);

        Assert.Equal(2, Decode(Air(Tornado, snrDb: 20), mode, probe: true).Count);
        Assert.Equal(2, heard.Count);
    }

    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void Auto_channels_are_the_seven_nwr_channels()
    {
        var settings = new Settings();
        settings.Current.Region = RadioRegion.All;
        var mode = new SameDecoderMode(settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.Equal(new[] { 162_400_000.0, 162_425_000, 162_450_000, 162_475_000, 162_500_000, 162_525_000, 162_550_000 }, mode.AutoChannelFrequencies);
        settings.Current.Region = RadioRegion.EuropeAfrica;
        Assert.Empty(mode.AutoChannelFrequencies);
        settings.Current.Region = RadioRegion.All;
        settings.Current.Same.Enabled = false;
        Assert.Empty(mode.AutoChannelFrequencies);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_sweep()
    {
        foreach (var snr in new[] { 0.0, 2, 4, 6, 8, 10 })
        {
            int voted = 0, single = 0;
            for (var seed = 0; seed < 20; seed++)
            {
                voted += Receive(Air(Tornado, snrDb: snr, seed: seed, carrierHz: 500, toneSeconds: 0, messageSeconds: 0, endOfMessage: false)).Count(e => e.Header?.Text == Tornado);
                single += Receive(Air(Tornado, snrDb: snr, seed: seed + 100, carrierHz: 500, toneSeconds: 0, messageSeconds: 0, endOfMessage: false, bursts: 1)).Count(e => e.Header?.Text == Tornado);
            }

            output.WriteLine($"{snr,4} dB: three copies {voted * 5,3}%, one copy {single * 5,3}%");
        }
    }
}
