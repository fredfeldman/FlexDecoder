using FlexDecoder.Core.Model;
using FlexDecoder.Core.Tracking;

namespace FlexDecoder.Core.Tests;

public sealed class AircraftTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Partial_update_keeps_previously_known_fields()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("ABC123", T0, Registration: "N123AB", Position: new GeoPosition(50, -30), GroundStationId: 7));

        tracker.Update(new AircraftState("ABC123", T0.AddMinutes(5), Flight: "UAL901"));

        var a = tracker.Find("ABC123");
        Assert.NotNull(a);
        Assert.Equal("N123AB", a.Registration);
        Assert.Equal("UAL901", a.Flight);
        Assert.Equal(new GeoPosition(50, -30), a.Position);
        Assert.Equal(7, a.GroundStationId);
        Assert.Equal(T0.AddMinutes(5), a.LastSeen);
    }

    [Fact]
    public void New_values_replace_old_ones()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("ABC123", T0, Position: new GeoPosition(50, -30), GroundStationId: 7));

        tracker.Update(new AircraftState("ABC123", T0.AddMinutes(1), Position: new GeoPosition(51, -35), GroundStationId: 3));

        var a = tracker.Find("ABC123")!;
        Assert.Equal(new GeoPosition(51, -35), a.Position);
        Assert.Equal(3, a.GroundStationId);
    }

    [Fact]
    public void An_out_of_order_update_does_not_move_last_seen_backwards()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("ABC123", T0.AddMinutes(10)));

        tracker.Update(new AircraftState("ABC123", T0));

        Assert.Equal(T0.AddMinutes(10), tracker.Find("ABC123")!.LastSeen);
    }

    [Fact]
    public void Ids_are_case_insensitive()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("abc123", T0));
        tracker.Update(new AircraftState("ABC123", T0));

        Assert.Single(tracker.Snapshot());
    }

    [Fact]
    public void RemoveStale_removes_only_old_aircraft_and_reports_change()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("OLD", T0));
        tracker.Update(new AircraftState("NEW", T0.AddHours(1)));
        var changes = 0;
        tracker.Changed += (_, _) => changes++;

        var removed = tracker.RemoveStale(T0.AddMinutes(30));

        Assert.Equal(1, removed);
        Assert.Null(tracker.Find("OLD"));
        Assert.NotNull(tracker.Find("NEW"));
        Assert.Equal(1, changes);
    }

    [Fact]
    public void RemoveStale_with_nothing_to_remove_raises_no_change()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("NEW", T0));
        var changes = 0;
        tracker.Changed += (_, _) => changes++;

        Assert.Equal(0, tracker.RemoveStale(T0.AddMinutes(-1)));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Update_raises_changed()
    {
        var tracker = new AircraftTracker();
        var changes = 0;
        tracker.Changed += (_, _) => changes++;

        tracker.Update(new AircraftState("ABC123", T0));

        Assert.Equal(1, changes);
    }

    [Theory]
    [InlineData("UAL901", "N123AB", "UAL901")]
    [InlineData(null, "N123AB", "N123AB")]
    [InlineData(null, null, "ABC123")]
    public void DisplayName_prefers_flight_then_registration_then_id(string? flight, string? registration, string expected)
    {
        Assert.Equal(expected, new AircraftState("ABC123", T0, registration, flight).DisplayName);
    }

    [Fact]
    public void A_late_update_does_not_replace_newer_values()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("ABC123", T0.AddMinutes(10), Position: new GeoPosition(51, -35)));

        tracker.Update(new AircraftState("ABC123", T0, Flight: "UAL901", Position: new GeoPosition(50, -30)));

        var a = tracker.Find("ABC123")!;
        Assert.Equal(new GeoPosition(51, -35), a.Position);
        Assert.Equal("UAL901", a.Flight);
    }

    [Fact]
    public void Merge_moves_an_entry_under_its_new_id()
    {
        var tracker = new AircraftTracker();
        tracker.Update(new AircraftState("UAL901", T0, Flight: "UAL901", Position: new GeoPosition(50, -30)));
        tracker.Update(new AircraftState("ABC123", T0.AddMinutes(1), Registration: "N123AB"));

        tracker.Merge("UAL901", "ABC123");

        var a = Assert.Single(tracker.Snapshot());
        Assert.Equal("ABC123", a.Id);
        Assert.Equal("UAL901", a.Flight);
        Assert.Equal("N123AB", a.Registration);
        Assert.Equal(new GeoPosition(50, -30), a.Position);
        Assert.Equal(T0.AddMinutes(1), a.LastSeen);
    }
}
