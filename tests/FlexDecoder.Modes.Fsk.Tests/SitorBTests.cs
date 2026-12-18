using FlexDecoder.Core.Decoding;
using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Dsp;
using FlexDecoder.Modes.Fsk.Navtex;
using FlexDecoder.Modes.Fsk.Sitor;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Modes.Fsk.Tests;

public sealed class SitorBTests : IDisposable
{
    private const double Rate = 2000;
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 6, 0, 0, TimeSpan.Zero);

    private const string Broadcast =
        "CQ CQ CQ DE COAST STATION\r\nWEATHER BULLETIN FOR SHIPPING ISSUED 0600 UTC\r\n" +
        "SEA AREA NORTH: WEST 5 TO 6, MODERATE, GOOD.\r\nSEA AREA SOUTH: SOUTHWEST 4, SLIGHT, GOOD.\r\nNNNN\r\n";

    private readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"fd-sitorb-{Guid.NewGuid():N}.json");
    private readonly string _textFolder = Path.Combine(Path.GetTempPath(), $"fd-sitorb-{Guid.NewGuid():N}");
    private readonly JsonSettingsService _settings;
    private readonly FrequencyDatabase _frequencies;

    public SitorBTests()
    {
        _settings = new JsonSettingsService(_settingsPath, NullLogger<JsonSettingsService>.Instance);
        _frequencies = new FrequencyDatabase(new BuiltInGroundStationDirectory(), _settings);
    }

    public void Dispose()
    {
        File.Delete(_settingsPath);
        if (Directory.Exists(_textFolder))
        {
            Directory.Delete(_textFolder, recursive: true);
        }
    }

    /// <summary>SITOR-B bits on the air: <paramref name="inverted"/> swaps the tones.</summary>
    private static float[] Air(bool[] bits, double shiftHz = 170, bool inverted = false, double centreHz = 0, double? snrDb = null,
        HfChannelProfile? profile = null, int seed = 1, double leadSeconds = 0.3, double tailSeconds = 0.3)
    {
        var sent = inverted ? [.. bits.Select(b => !b)] : bits;
        var iq = new float[(int)(leadSeconds * Rate) * 2]
            .Concat(FskModulator.Modulate(sent, Rate, 100, shiftHz, centreHz))
            .Concat(new float[(int)(tailSeconds * Rate) * 2])
            .ToArray();
        if (snrDb is { } snr)
        {
            var power = HfChannelSimulator.MeanPower(FskModulator.Modulate(sent.Take(100), Rate, 100, shiftHz));
            iq = HfChannelSimulator.Apply(iq, Rate, profile ?? HfChannelProfile.Awgn, power, snr, 0, 0, 0, new Random(seed));
        }

        return iq;
    }

    private SitorBDecoderMode Mode(string? folder = null) => new(_settings, _frequencies, folder);

    private static (List<DecodedMessage> Lines, List<SitorReception> Transmissions, string Live) Run(
        SitorBDecoderMode mode, float[] iq, double hz = 8_000_000, bool probe = false)
    {
        var lines = new List<DecodedMessage>();
        var transmissions = new List<SitorReception>();
        var live = new System.Text.StringBuilder();
        mode.TransmissionEnded += (_, r) => transmissions.Add(r);
        mode.TextReceived += (_, u) => live.Append(u.Text);
        using var decoder = mode.CreateDecoder(new ChannelContext(hz, Rate, "test", e => lines.Add(Assert.IsType<DecodedMessage>(e)), probe));
        const int block = 400;
        for (var i = 0; i < iq.Length; i += block * 2)
        {
            decoder.Process(iq.AsSpan(i, Math.Min(block * 2, iq.Length - i)), Start + TimeSpan.FromSeconds(i / 2 / Rate));
        }

        decoder.Flush();
        return (lines, transmissions, live.ToString());
    }

    private static string Clean(string text) => text.Replace("\r", "");

    [Theory]
    [InlineData(170, false)]
    [InlineData(170, true)]
    [InlineData(200, false)]
    [InlineData(400, false)]
    [InlineData(400, true)]
    public void Broadcast_text_is_received_at_every_shift_and_polarity(double shiftHz, bool inverted)
    {
        var (lines, transmissions, live) = Run(Mode(), Air(SitorBEncoder.Encode(Broadcast), shiftHz, inverted, centreHz: 40));

        var t = Assert.Single(transmissions);
        Assert.Contains("WEATHER BULLETIN FOR SHIPPING ISSUED 0600 UTC", t.Transmission.Text);
        Assert.Contains("SEA AREA SOUTH: SOUTHWEST 4, SLIGHT, GOOD.", t.Transmission.Text);
        Assert.Equal(0, t.Transmission.Errors);
        Assert.Equal(shiftHz, t.ShiftHz);
        Assert.Equal(inverted, t.Inverted);
        Assert.Equal(Clean(t.Transmission.Text), Clean(live));
        Assert.Contains(lines, m => m.Summary == "SEA AREA NORTH: WEST 5 TO 6, MODERATE, GOOD." && m.Raw as string == m.Summary);
        Assert.Contains(lines, m => m.Fields.Any(f => f.Key == "Shift" && f.Value == $"{shiftHz:0} Hz{(inverted ? ", inverted" : "")}"));
    }

    [Fact]
    public void Idle_between_broadcasts_splits_them_into_transmissions()
    {
        var gap = new float[(int)((SitorBroadcastAssembler.DefaultIdleSeconds + 10) * Rate) * 2];
        var iq = Air(SitorBEncoder.Encode("FIRST BULLETIN: GALE WARNING IN FORCE.\r\n"))
            .Concat(gap)
            .Concat(Air(SitorBEncoder.Encode("SECOND BULLETIN: NO WARNINGS.\r\n")))
            .ToArray();

        var (_, transmissions, _) = Run(Mode(), iq);

        Assert.Equal(2, transmissions.Count);
        Assert.Contains("FIRST BULLETIN", transmissions[0].Transmission.Text);
        Assert.Contains("SECOND BULLETIN", transmissions[1].Transmission.Text);
        Assert.True(transmissions[1].Transmission.Start - transmissions[0].Transmission.End > TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Long_broadcast_is_cut_into_parts_at_line_ends()
    {
        var assembler = new SitorBroadcastAssembler(maxCharacters: 50);
        var ended = new List<SitorTransmission>();
        var time = Start;
        foreach (var ch in string.Concat(Enumerable.Repeat("THIRTY CHARACTERS OF TEXT....\r\n", 5)))
        {
            time = time.AddSeconds(0.14);
            if (assembler.Add(ch, time) is { } t)
            {
                ended.Add(t);
            }
        }

        ended.Add(assembler.End()!);

        Assert.Equal([1, 2, 3], ended.Select(t => t.Part));
        Assert.Equal([true, true, false], ended.Select(t => t.Continues));
        Assert.All(ended.SkipLast(1), t => Assert.EndsWith("\n", t.Text));
        // Carriage returns are not counted: 29 characters and a line feed per line.
        Assert.Equal(5 * 30, ended.Sum(t => t.Characters));
    }

    [Fact]
    public void Navtex_message_inside_a_broadcast_is_recognised()
    {
        var text = "COAST STATION TRAFFIC LIST\r\n" + NavtexEncoder.Message('K', 'A', 7, "NAVAREA WARNING: BUOY ADRIFT IN POSITION 51N 002E.") + "\r\nEND OF BROADCAST\r\n";

        var (_, transmissions, _) = Run(Mode(), Air(SitorBEncoder.Encode(text)));

        var t = Assert.Single(transmissions).Transmission;
        var navtex = Assert.Single(t.Navtex);
        Assert.Equal("KA07", navtex.Id);
        Assert.True(navtex.Complete);
        Assert.Contains("END OF BROADCAST", t.Text);
    }

    [Fact]
    public void Finished_transmission_is_saved_as_text_with_its_station()
    {
        _frequencies.AddBookmark(new KnownFrequency(8_000_000, SitorBDecoderMode.ModeId, "Test Coast Radio", ModeCategory.Maritime, 0, 340, IsBookmark: true));

        var t = Assert.Single(Run(Mode(_textFolder), Air(SitorBEncoder.Encode(Broadcast))).Transmissions);

        Assert.Equal("Test Coast Radio", t.Station);
        Assert.NotNull(t.SavedPath);
        var saved = File.ReadAllText(t.SavedPath);
        Assert.StartsWith("SITOR-B 8000.0 kHz Test Coast Radio", saved);
        Assert.Contains("WEATHER BULLETIN FOR SHIPPING", saved);
    }

    [Fact]
    public void Probe_reports_lines_but_saves_and_announces_nothing()
    {
        var (lines, transmissions, live) = Run(Mode(_textFolder), Air(SitorBEncoder.Encode(Broadcast)), probe: true);

        Assert.NotEmpty(lines);
        Assert.Empty(transmissions);
        Assert.Equal("", live);
        Assert.False(Directory.Exists(_textFolder));
    }

    [Fact]
    public void Brings_the_sitorb_frequencies_of_the_database_while_enabled()
    {
        var mode = Mode();
        var reloads = 0;
        mode.AutoChannelsChanged += (_, _) => reloads++;

        _frequencies.AddBookmark(new KnownFrequency(12_345_600, SitorBDecoderMode.ModeId, "Coast", ModeCategory.Maritime, 0, 340, IsBookmark: true));

        Assert.Contains(12_345_600, mode.AutoChannelFrequencies);
        Assert.True(reloads > 0);
        _settings.Current.SitorB.Enabled = false;
        Assert.Empty(mode.AutoChannelFrequencies);
    }

    [Theory]
    [InlineData("Awgn", 3)]
    [InlineData("Moderate", 15)]
    public void Weak_and_fading_broadcast_still_reads(string profileName, double snrDb)
    {
        var profile = (HfChannelProfile)typeof(HfChannelProfile).GetProperty(profileName)!.GetValue(null)!;
        var text = string.Concat(Enumerable.Repeat(Broadcast, 2));

        var t = Assert.Single(Run(Mode(), Air(SitorBEncoder.Encode(text), 170, snrDb: snrDb, profile: profile, seed: 3)).Transmissions).Transmission;

        Assert.Contains("SHIPPING", t.Text);
        Assert.True(t.CharacterErrorRate < 0.05, $"{t.Errors} of {t.Characters} lost");
    }
}
