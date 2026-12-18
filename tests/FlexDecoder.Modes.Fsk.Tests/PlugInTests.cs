using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Dsc;
using FlexDecoder.Modes.Fsk.Navtex;
using FlexDecoder.Modes.Fsk.Rtty;
using FlexDecoder.Modes.Fsk.Sitor;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class PlugInTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 3, 0, 0, TimeSpan.Zero);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fd-fsk-{Guid.NewGuid():N}.json");
    private readonly JsonSettingsService _settings;

    public PlugInTests() => _settings = new JsonSettingsService(_path, NullLogger<JsonSettingsService>.Instance);

    public void Dispose() => File.Delete(_path);

    private static List<DecodedMessage> Run(IDecoderMode mode, double hz, float[] iq, double rate)
    {
        var messages = new List<DecodedMessage>();
        using var decoder = mode.CreateDecoder(new ChannelContext(hz, rate, "test", e => messages.Add(Assert.IsType<DecodedMessage>(e))));
        const int block = 500;
        for (var i = 0; i < iq.Length; i += block * 2)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block * 2, iq.Length - i)), Start + TimeSpan.FromSeconds(i / 2 / rate));
        }

        decoder.Flush();
        return messages;
    }

    [Fact]
    public void Navtex_and_dsc_bring_their_frequencies_while_enabled()
    {
        var navtex = new NavtexDecoderMode(_settings);
        var dsc = new DscDecoderMode(_settings);
        Assert.Equal([424_000, 490_000, 518_000, 4_209_500], navtex.AutoChannelFrequencies);
        Assert.Contains(8_414_500, dsc.AutoChannelFrequencies);

        _settings.Current.Navtex.Enabled = false;
        Assert.Empty(navtex.AutoChannelFrequencies);
    }

    [Fact]
    public void Navtex_message_is_timed_from_its_zczc()
    {
        var mode = new NavtexDecoderMode(_settings);
        NavtexReception? heard = null;
        mode.MessageDecoded += (_, r) => heard = r;
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'E', 15, NavtexTests.Body), phasingPairs: 60);

        var m = Assert.Single(Run(mode, 518_000, NavtexTests.Air(bits), NavtexTests.Rate));

        Assert.Equal("navtex", m.ModeId);
        Assert.StartsWith("SE15 Meteorological forecast: GALE WARNING NR 042", m.Summary);

        // ZCZC follows 0.3 s of silence and 60 phasing pairs (8.4 s), plus a letters shift (0.14 s).
        Assert.Equal(0.3 + 8.4 + 0.14, (m.Time - Start).TotalSeconds, 1);
        Assert.Equal("S", m.Fields.Single(f => f.Key == "Station").Value);
        Assert.NotNull(heard);
        Assert.Null(heard.Sender);
    }

    [Fact]
    public void Navtex_sender_is_named_from_the_receiver_location()
    {
        _settings.Current.Receiver.Latitude = 54.3; // Hamburg: S on 518 kHz is Pinneberg, not NAVAREA XI's Sandakan
        _settings.Current.Receiver.Longitude = 10.0;
        var mode = new NavtexDecoderMode(_settings);
        NavtexReception? heard = null;
        mode.MessageDecoded += (_, r) => heard = r;
        var bits = SitorBEncoder.Encode(NavtexEncoder.Message('S', 'E', 15, NavtexTests.Body), phasingPairs: 60);

        var m = Assert.Single(Run(mode, 518_000, NavtexTests.Air(bits), NavtexTests.Rate));

        Assert.StartsWith("S: Pinneberg (DEU), ", m.Fields.Single(f => f.Key == "Station").Value);
        Assert.Equal("Pinneberg", heard?.Sender?.Station.Name);
    }

    [Fact]
    public void Dsc_call_reaches_the_message_list()
    {
        var mode = new DscDecoderMode(_settings);

        var m = Assert.Single(Run(mode, 8_414_500, NavtexTests.Air(DscEncoder.Encode(DscTests.Distress)), NavtexTests.Rate));

        Assert.StartsWith("DISTRESS from 366123450 (USA): Sinking", m.Summary);
        Assert.Contains(m.Fields, f => f.Key == "Position" && f.Value == "25°30'N 080°15'W");
        Assert.Contains(m.Fields, f => f.Key == "Check" && f.Value == "ECC good");
    }

    [Fact]
    public void Rtty_lines_reach_the_message_list()
    {
        var text = string.Concat(Enumerable.Repeat("ZCZC WEATHER REPORT 1200 UTC WIND 270 15KT\r\n", 4));
        var halves = RttyEncoder.EncodeHalfBits(text);
        var iq = FskModulator.Modulate(halves, 4000, 100, 450, 25);

        var messages = Run(new RttyDecoderMode(), 10_100_800, iq, 4000);

        Assert.Contains(messages, m => m.Summary == "ZCZC WEATHER REPORT 1200 UTC WIND 270 15KT");
        Assert.Contains(messages, m => m.Fields.Any(f => f.Key == "Shift" && f.Value == "450 Hz"));
    }
}
