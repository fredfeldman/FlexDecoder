using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;
using FlexDecoder.Modes.Vdl2;

namespace FlexDecoder.Modes.Vdl2.Tests;

/// <summary>The channels the VDL2 mode brings by itself, from the frequency database, behind the Settings switch.</summary>
public sealed class AutoChannelTests
{
    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    [Fact]
    public void The_25_khz_channels_from_136_700_to_136_975_mhz_while_switched_on()
    {
        var settings = new Settings();
        var mode = new Vdl2DecoderMode(null, settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.True(settings.Current.Vdl2.Enabled);

        var expected = Enumerable.Range(0, 12).Select(i => 136_700_000.0 + (25_000 * i)).ToList();
        Assert.Equal(expected, mode.AutoChannelFrequencies);

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        settings.Current.Vdl2.Enabled = false;
        mode.ReloadChannels();
        Assert.Empty(mode.AutoChannelFrequencies);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void The_database_names_the_common_signalling_channel()
    {
        var settings = new Settings();
        var db = new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings);
        var csc = Assert.Single(db.All, f => f.ModeId == Vdl2DecoderMode.ModeId && f.FrequencyHz == 136_975_000);
        Assert.Contains("common signalling", csc.Name);
    }

    [Fact]
    public void Without_settings_or_database_no_channels()
    {
        Assert.Empty(new Vdl2DecoderMode().AutoChannelFrequencies);
        Assert.Empty(new Vdl2DecoderMode(null, new Settings()).AutoChannelFrequencies);
    }
}
