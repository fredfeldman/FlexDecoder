using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Aprs.Tests;

/// <summary>The channels the APRS mode brings by itself, from the frequency database, behind the Settings switch.</summary>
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
    public void Every_aprs_frequency_in_the_database_while_switched_on()
    {
        var settings = new Settings();
        settings.Current.Region = RadioRegion.All;
        var mode = new AprsDecoderMode(settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.True(settings.Current.Aprs.Enabled);

        var hz = mode.AutoChannelFrequencies;
        Assert.Contains(AprsDecoderMode.NorthAmericaHz, hz);
        Assert.Contains(144_800_000, hz);
        Assert.Equal(9, hz.Count);
        Assert.Equal(hz.Order(), hz);

        // In Europe, only 144.800 MHz and the satellites.
        settings.Current.Region = RadioRegion.EuropeAfrica;
        Assert.Equal([144_800_000, 145_825_000], mode.AutoChannelFrequencies);
        settings.Current.Region = RadioRegion.All;

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        settings.Current.Aprs.Enabled = false;
        mode.ReloadChannels();
        Assert.Empty(mode.AutoChannelFrequencies);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Without_settings_or_database_no_channels()
    {
        Assert.Empty(new AprsDecoderMode().AutoChannelFrequencies);
        Assert.Empty(new AprsDecoderMode(new Settings()).AutoChannelFrequencies);
    }
}
