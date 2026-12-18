using FlexDecoder.Core.Frequencies;
using FlexDecoder.Core.GroundStations;
using FlexDecoder.Core.Settings;

namespace FlexDecoder.Modes.Ais.Tests;

public sealed class TrackerTests
{
    private sealed class Settings : ISettingsService
    {
        public AppSettings Current { get; } = new();

        public void Save()
        {
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static AisReception Heard(AisBitWriter w, int bits, DateTimeOffset at)
    {
        var bytes = w.ToBytes();
        return new AisReception(at, AisLink.ChannelAHz, AisParser.Parse(bytes, bits), "", 20);
    }

    private static AisBitWriter Position(uint mmsi, double lat, double lon, double sog = 10) => new AisBitWriter()
        .U(1, 6).U(0, 2).U(mmsi, 30).U(0, 4).S(0, 8).U((long)(sog * 10), 10).B(true)
        .S((long)Math.Round(lon * 600_000), 28).S((long)Math.Round(lat * 600_000), 27)
        .U(900, 12).U(90, 9).U(10, 6).U(0, 2).U(0, 3).B(false).U(0, 19);

    [Fact]
    public void Both_ais_channels_and_the_long_range_ones_come_from_the_database()
    {
        var settings = new Settings();
        var mode = new AisDecoderMode(settings, new FrequencyDatabase(new BuiltInGroundStationDirectory(), settings));
        Assert.True(settings.Current.Ais.Enabled);
        Assert.Equal([156_775_000, 156_825_000, AisLink.ChannelAHz, AisLink.ChannelBHz], mode.AutoChannelFrequencies);

        var changed = 0;
        mode.AutoChannelsChanged += (_, _) => changed++;
        settings.Current.Ais.Enabled = false;
        mode.ReloadChannels();
        Assert.Empty(mode.AutoChannelFrequencies);
        Assert.Equal(1, changed);
        Assert.Empty(new AisDecoderMode().AutoChannelFrequencies);
    }

    [Fact]
    public void Position_and_static_data_merge_into_one_vessel_with_a_track()
    {
        var tracker = new VesselTracker();
        tracker.Add(Heard(Position(235_000_001, 50.9, -1.4), 168, T0));
        tracker.Add(Heard(Position(235_000_001, 50.9, -1.4001), 168, T0.AddSeconds(10))); // ~7 m: no new track point
        tracker.Add(Heard(Position(235_000_001, 50.9, -1.39), 168, T0.AddSeconds(60)));

        var static5 = new AisBitWriter().U(5, 6).U(0, 2).U(235_000_001, 30).U(0, 2).U(9_000_001, 30).Text("GBXX", 7)
            .Text("SOLENT STAR", 20).U(60, 8).U(100, 9).U(20, 9).U(10, 6).U(10, 6).U(1, 4).U(12, 4).U(16, 5).U(8, 5).U(30, 6)
            .U(55, 8).Text("SOUTHAMPTON", 20).B(false).B(false);
        tracker.Add(Heard(static5, 424, T0.AddSeconds(70)));

        var v = Assert.Single(tracker.Snapshot());
        Assert.Equal("SOLENT STAR", v.Label);
        Assert.Equal("GBXX", v.Callsign);
        Assert.Equal("SOUTHAMPTON", v.Destination);
        Assert.Equal(60, v.ShipType);
        Assert.Equal(120, v.Dimensions!.Length);
        Assert.Equal(2, v.Track.Count);
        Assert.Equal(-1.39, v.Position!.Value.Longitude, 6);
        Assert.Equal(10, v.SpeedKn);
        Assert.Equal(T0.AddSeconds(60), v.PositionHeard);
        Assert.Equal(4, v.Messages);
        Assert.Equal("Class A", v.Kind);
        Assert.False(v.Alert);
    }

    [Fact]
    public void Sart_is_an_alert_and_old_stations_expire()
    {
        var tracker = new VesselTracker();
        tracker.Add(Heard(Position(970_123_456, 50, -1, 0), 168, T0));
        tracker.Add(Heard(Position(235_000_002, 50, -1.1), 168, T0.AddMinutes(30)));

        var sart = tracker.Find("970123456")!;
        Assert.True(sart.Alert);
        Assert.Equal("AIS-SART", sart.Kind);

        Assert.Equal(1, tracker.Expire(T0.AddMinutes(61)));
        Assert.Equal("235000002", Assert.Single(tracker.Snapshot()).Mmsi);
    }

    [Fact]
    public void A_base_stations_safety_broadcast_is_not_an_alert()
    {
        var tracker = new VesselTracker();
        var warning = new AisBitWriter().U(14, 6).U(0, 2).U(2_320_001, 30).U(0, 2).Text("GALE WARNING", 12);
        tracker.Add(Heard(warning, warning.Length, T0));

        var station = Assert.Single(tracker.Snapshot());
        Assert.Equal("Base station", station.Kind);
        Assert.False(station.Alert);
    }

    [Fact]
    public void Messages_about_other_stations_do_not_create_vessels()
    {
        var tracker = new VesselTracker();
        var ack = new AisBitWriter().U(7, 6).U(0, 2).U(2_320_001, 30).U(0, 2).U(235_000_001, 30).U(0, 2);
        tracker.Add(Heard(ack, 72, T0));
        Assert.Equal(0, tracker.Count);
    }
}
