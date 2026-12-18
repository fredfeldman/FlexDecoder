namespace FlexDecoder.Modes.Aprs.Tests;

/// <summary>The station list the map draws from, fed with packets from the APRS 1.2 examples.</summary>
public sealed class StationTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AprsReception Heard(string monitor, DateTimeOffset time)
    {
        var frame = Ax25Frame.ParseMonitor(monitor);
        return new AprsReception(time, 144_390_000, frame, AprsParser.Parse(frame));
    }

    [Fact]
    public void Packet_names_whose_position_it_is()
    {
        var own = AprsParser.Parse(Ax25Frame.ParseMonitor("N0CALL-9>APRS:!4903.50N/07201.75W>Test"));
        Assert.Equal("N0CALL-9", own.Station);
        Assert.False(own.IsObject);
        Assert.Equal("/>", own.Symbol);
        Assert.Equal("Car", own.SymbolName);

        var obj = AprsParser.Parse(Ax25Frame.ParseMonitor("N0CALL>APRS:;LEADER   *092345z4903.50N/07201.75W>088/036"));
        Assert.Equal("LEADER", obj.Station);
        Assert.True(obj.IsObject);
        Assert.False(obj.Killed);

        var item = AprsParser.Parse(Ax25Frame.ParseMonitor("N0CALL>APRS:)AID#2_4903.50N/07201.75WA"));
        Assert.Equal("AID#2", item.Station);
        Assert.True(item.Killed);

        var relayed = AprsParser.Parse(Ax25Frame.ParseMonitor("IGATE>APRS:}WB4APR-14>APRS,TCPIP,G9RXG*:!4903.50N/07201.75W-Test"));
        Assert.Equal("WB4APR-14", relayed.Station);
        Assert.Equal("/-", relayed.Symbol);
    }

    [Fact]
    public void Station_is_added_moved_and_tracked()
    {
        var tracker = new AprsStationTracker();
        var changes = 0;
        tracker.Changed += (_, _) => changes++;

        Assert.True(tracker.Add(Heard("N0CALL-9>APRS:!4903.50N/07201.75W>Test", T0)));
        Assert.True(tracker.Add(Heard("N0CALL-9>APRS:!4903.50N/07201.75W>Test", T0.AddMinutes(1))));
        Assert.True(tracker.Add(Heard("N0CALL-9>APRS:!4904.50N/07201.75W>Moved", T0.AddMinutes(2))));

        var s = Assert.Single(tracker.Snapshot());
        Assert.Equal("N0CALL-9", s.Id);
        Assert.Equal(49 + 4.5 / 60, s.Position!.Value.Latitude, 6);
        Assert.Equal(2, s.Track.Count);  // the repeated position is not a new point
        Assert.Equal(3, s.Packets);
        Assert.Equal(T0, s.FirstHeard);
        Assert.Equal(T0.AddMinutes(2), s.LastHeard);
        Assert.Equal("Car", s.SymbolName);
        Assert.Contains("Moved", s.Summary);
        Assert.Null(s.ReportedBy);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void Stations_without_position_are_listed_and_keep_their_last_position()
    {
        var tracker = new AprsStationTracker();
        Assert.True(tracker.Add(Heard("N0CALL>APRS:>Net tonight", T0)));
        var s = Assert.Single(tracker.Snapshot());
        Assert.Null(s.Position);
        Assert.Empty(s.Track);
        Assert.Null(s.PositionHeard);
        Assert.Equal("N0CALL>APRS:>Net tonight", s.Raw);

        tracker.Add(Heard("N0CALL>APRS:!4903.50N/07201.75W-", T0.AddMinutes(1)));
        tracker.Add(Heard("N0CALL>APRS::WU2Z     :Testing", T0.AddMinutes(2)));
        s = Assert.Single(tracker.Snapshot());
        Assert.NotNull(s.Position);
        Assert.Equal(T0.AddMinutes(1), s.PositionHeard);
        Assert.Equal(T0.AddMinutes(2), s.LastHeard);
        Assert.Equal("Message", s.LastPacket.Type);
        Assert.Equal("House", s.SymbolName);  // a packet without a symbol keeps the last one
        Assert.Equal(3, s.Packets);
    }

    [Fact]
    public void Objects_are_kept_under_their_name_and_removed_when_killed()
    {
        var tracker = new AprsStationTracker();
        tracker.Add(Heard("N0CALL>APRS:;LEADER   *092345z4903.50N/07201.75W>088/036", T0));
        var s = Assert.Single(tracker.Snapshot());
        Assert.Equal("LEADER", s.Id);
        Assert.True(s.IsObject);
        Assert.Equal("N0CALL", s.ReportedBy);

        Assert.True(tracker.Add(Heard("N0CALL>APRS:;LEADER   _092345z4903.50N/07201.75W>088/036", T0.AddMinutes(1))));
        Assert.Equal(0, tracker.Count);
        Assert.False(tracker.Add(Heard("N0CALL>APRS:)AID#2_4903.50N/07201.75WA", T0)));  // nothing to kill
    }

    [Fact]
    public void Relayed_traffic_is_placed_under_its_originator()
    {
        var tracker = new AprsStationTracker();
        tracker.Add(Heard("IGATE>APRS:}WB4APR-14>APRS,TCPIP,G9RXG*:!4903.50N/07201.75W-Test", T0));
        var s = Assert.Single(tracker.Snapshot());
        Assert.Equal("WB4APR-14", s.Id);
        Assert.Equal("IGATE", s.ReportedBy);
    }

    [Fact]
    public void Old_stations_expire_and_the_list_is_newest_first()
    {
        var tracker = new AprsStationTracker();
        tracker.Add(Heard("OLD>APRS:!4903.50N/07201.75W-", T0));
        tracker.Add(Heard("NEW>APRS:!4803.50N/07201.75W-", T0.AddHours(2)));
        Assert.Equal(["NEW", "OLD"], tracker.Snapshot().Select(s => s.Id));

        Assert.Equal(0, tracker.Expire(T0 + AprsStationTracker.MaxAge));
        Assert.Equal(1, tracker.Expire(T0 + AprsStationTracker.MaxAge + TimeSpan.FromSeconds(1)));
        Assert.Equal("NEW", Assert.Single(tracker.Snapshot()).Id);
    }

    [Fact]
    public void Track_is_capped()
    {
        var tracker = new AprsStationTracker();
        for (var i = 0; i < AprsStationTracker.MaxTrackPoints + 20; i++)
        {
            tracker.Add(Heard($"CAR>APRS:!49{i / 60:00}.{i % 60:00}N/07201.75W>", T0.AddSeconds(i)));
        }

        var s = Assert.Single(tracker.Snapshot());
        Assert.Equal(AprsStationTracker.MaxTrackPoints, s.Track.Count);
        Assert.Equal(s.Position, s.Track[^1]);
    }
}
