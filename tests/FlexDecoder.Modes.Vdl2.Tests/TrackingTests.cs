using FlexDecoder.Core.Tracking;
using FlexDecoder.Modes.Vdl2;

namespace FlexDecoder.Modes.Vdl2.Tests;

public class TrackingTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 11, 19, 53, 43, TimeSpan.Zero);

    [Fact]
    public void A_downlink_gives_address_registration_and_flight()
    {
        var frame = AvlcFrame.TryParse(Convert.FromHexString(AvlcTests.CpdlcWilco))!;

        var state = Vdl2DecoderMode.AircraftIn(frame, At);

        Assert.NotNull(state);
        Assert.Equal("ADC2A7", state.Id);
        Assert.Equal("N986NN", state.Registration);
        Assert.Equal("AA0531", state.Flight);
        Assert.Null(state.Position);
        Assert.Equal(At, state.LastSeen);
    }

    [Fact]
    public void An_uplink_tracks_the_aircraft_it_is_sent_to()
    {
        var frame = Parse(new Vdl2Address(1, 0xABCDEF), new Vdl2Address(5, 0x27AC65));
        Assert.Equal("ABCDEF", Vdl2DecoderMode.AircraftIn(frame, At)?.Id);
    }

    [Fact]
    public void A_frame_between_ground_stations_tracks_nothing()
    {
        var frame = Parse(new Vdl2Address(4, 0x10A3F1), new Vdl2Address(5, 0x27AC65));
        Assert.Null(Vdl2DecoderMode.AircraftIn(frame, At));
    }

    [Fact]
    public void Live_channels_feed_the_tracker_and_trial_decodes_do_not()
    {
        var tracker = new AircraftTracker();
        var mode = new Vdl2DecoderMode(tracker);
        var signal = BurstRoundTripTests.AcarsBurst(seed: 11, ".N12345", "AB1234");

        BurstRoundTripTests.Decode(signal, mode, probe: true);
        Assert.Empty(tracker.Snapshot());

        BurstRoundTripTests.Decode(signal, mode);
        var aircraft = Assert.Single(tracker.Snapshot());
        Assert.Equal("ABCDEF", aircraft.Id);
        Assert.Equal("N12345", aircraft.Registration);
        Assert.Equal("AB1234", aircraft.Flight);
    }

    /// <summary>An RR frame (no information field) with a good FCS.</summary>
    private static AvlcFrame Parse(Vdl2Address destination, Vdl2Address source)
    {
        byte[] body = [.. AvlcFrame.WriteAddress(destination, false, last: false), .. AvlcFrame.WriteAddress(source, false, last: true), 0x31];
        var crc = Hdlc.Crc(body);
        return AvlcFrame.TryParse([.. body, (byte)(crc & 0xFF), (byte)(crc >> 8)])!;
    }
}
