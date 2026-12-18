using FlexDecoder.Core.Decoding;
using FlexDecoder.Dsp;
using FlexDecoder.Simulation;

namespace FlexDecoder.Identify.Tests;

public sealed class TrackerTests : IDisposable
{
    private static readonly Harness Harness = new();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "FlexDecoderTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    /// <summary>250 Bd FSK with 500 Hz shift: no signature describes it.</summary>
    private static Identification Odd(double centreHz, int seed, DateTimeOffset? time = null)
    {
        var random = new Random(seed);
        var bits = Enumerable.Range(0, 2500).Select(_ => random.Next(2) == 1).ToArray();
        var signal = new SyntheticSignal("odd", FskModulator.Modulate(bits, SyntheticSignals.Rate, 250, 500), centreHz);
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, 20, seed) with { Source = "test" };
        var result = Harness.Run(capture, centreHz, probe: false)!;
        return time is { } t ? result with { Time = t } : result;
    }

    private static Identification Known(string type, int seed)
    {
        var signal = SyntheticSignals.Make(type, 10, new Random(seed));
        var capture = Harness.Capture(signal, HfChannelProfile.Awgn, 20, seed) with { Source = "test" };
        return Harness.Run(capture, signal.CentreHz, probe: false)!;
    }

    [Fact]
    public void An_unidentified_signal_opens_a_track_with_its_format_and_later_hearings_count_against_it()
    {
        var tracker = new SignalTracker(null);
        var first = Odd(9_123_000, 1);
        Assert.True((first.Best?.Match ?? 0) < SignalTracker.UnknownMatch, $"best {first.Best?.Signature.Id} {first.Best?.Match:0.00}");

        var opened = tracker.Observe(first)!;
        Assert.True(opened.IsNew);
        var track = opened.Track;
        Assert.Equal(TrackStatus.Open, track.Status);
        Assert.Equal(Modulation.Fsk, track.Format.Modulation);
        Assert.InRange(track.Format.SymbolRates![0], 240, 260);
        Assert.InRange(track.Format.ShiftHz![0], 450, 550);
        Assert.Equal(9123.0, Assert.Single(track.Rule.FrequenciesKhz), 1);

        // Heard again (other content, other noise): the same track, not a new one.
        var again = tracker.Observe(Odd(9_123_000, 2))!;
        Assert.False(again.IsNew);
        Assert.Equal(track.Id, again.Track.Id);
        Assert.True(again.Match >= track.Rule.MinMatch, $"match {again.Match:0.00}");
        Assert.Equal(2, again.Track.Hearings);
        Assert.Single(tracker.All);

        // The same kind of signal far away is another station: another track.
        Assert.True(tracker.Observe(Odd(11_400_000, 3))!.IsNew);
        Assert.Equal(2, tracker.All.Count);
    }

    [Fact]
    public void A_signal_the_identifier_names_well_is_not_tracked_unless_asked()
    {
        var tracker = new SignalTracker(null);
        var rtty = Known("rtty50", 4);
        Assert.Null(tracker.Observe(rtty));
        Assert.Empty(tracker.All);

        // Tracked by hand: from then on its hearings are counted.
        var track = tracker.Track(rtty, "DWD Pinneberg");
        Assert.Equal("DWD Pinneberg", track.Name);
        var heard = tracker.Observe(Known("rtty50", 5));
        Assert.Equal(track.Id, heard?.Track.Id);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    public void PACTOR_III_is_named_and_not_tracked(int seed)
    {
        // Its 18 tones run together in the spectrum: it is told by its 100 Bd clock across 2.2 kHz.
        var tracker = new SignalTracker(null);
        var p3 = Known("pactor3", seed);
        Assert.Equal("pactor3", p3.Best?.Signature.Id);
        Assert.True(p3.Best!.Match >= SignalTracker.UnknownMatch, $"match {p3.Best.Match:0.00}");
        Assert.Null(tracker.Observe(p3));
    }

    [Fact]
    public void The_rule_limits_hearings_to_its_frequencies_and_hours()
    {
        var tracker = new SignalTracker(null);
        var noon = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var track = tracker.Observe(Odd(9_123_000, 1, noon))!.Track;
        tracker.Update(track.Id, t => t with { Rule = t.Rule with { HoursUtc = [11, 12, 13] } });

        Assert.Equal(track.Id, tracker.Observe(Odd(9_123_000, 2, noon.AddHours(1)))!.Track.Id);

        // Out of hours: not this track (a new one opens instead).
        var night = tracker.Observe(Odd(9_123_000, 3, noon.AddHours(10)))!;
        Assert.NotEqual(track.Id, night.Track.Id);
        Assert.True(night.IsNew);
    }

    [Fact]
    public void A_dismissed_track_still_takes_its_hearings_so_none_is_opened_again()
    {
        var tracker = new SignalTracker(null);
        var track = tracker.Observe(Odd(9_123_000, 1))!.Track;
        tracker.Update(track.Id, t => t with { Status = TrackStatus.Dismissed });
        var heard = tracker.Observe(Odd(9_123_000, 2))!;
        Assert.Equal(track.Id, heard.Track.Id);
        Assert.Single(tracker.All);
    }

    [Fact]
    public void Tracks_merge_and_refine_from_their_hearings()
    {
        var tracker = new SignalTracker(null);
        var a = tracker.Observe(Odd(9_123_000, 1))!.Track;
        tracker.Observe(Odd(9_123_000, 2));
        var b = tracker.Observe(Odd(11_400_000, 3))!.Track;
        tracker.Update(b.Id, t => t with { Notes = "same net, second channel" });

        var merged = tracker.Merge(b.Id, a.Id)!;
        Assert.Single(tracker.All);
        Assert.Equal(3, merged.Hearings);
        Assert.Equal([9123.0, 11400.0], merged.Rule.FrequenciesKhz);
        Assert.Contains("second channel", merged.Notes);

        var refined = tracker.Refine(a.Id)!;
        Assert.Equal(Modulation.Fsk, refined.Format.Modulation);
        Assert.InRange(refined.Format.ShiftHz![0], 450, 550);
        Assert.Equal(merged.Name, refined.Format.Name);
        Assert.Equal(SignalTracker.FormatId(a.Id), refined.Format.Id);

        // Now heard on the second channel too.
        Assert.Equal(a.Id, tracker.Observe(Odd(11_400_000, 4))!.Track.Id);
    }

    [Fact]
    public void Tracks_are_kept_in_their_file()
    {
        var path = Path.Combine(_dir, "tracked-signals.json");
        string id;
        using (var tracker = new SignalTracker(path))
        {
            id = tracker.Observe(Odd(9_123_000, 1))!.Track.Id;
            tracker.Update(id, t => t with
            {
                Name = "Mystery 250 Bd",
                Status = TrackStatus.Identified,
                Notes = "ARQ, 1.2 s cycle",
                Format = t.Format with { Notes = "Bursts of 0.4 s, sync word 0x3F" },
            });
        }

        using var reopened = new SignalTracker(path);
        var track = Assert.Single(reopened.All);
        Assert.Equal(id, track.Id);
        Assert.Equal("Mystery 250 Bd", track.Name);
        Assert.Equal(TrackStatus.Identified, track.Status);
        Assert.Equal("ARQ, 1.2 s cycle", track.Notes);
        Assert.Equal("Bursts of 0.4 s, sync word 0x3F", track.Format.Notes);
        Assert.Equal(Modulation.Fsk, track.Format.Modulation);
        var sighting = Assert.Single(track.Sightings);
        Assert.Equal(track.Sightings[0].Features.CentreHz, sighting.FrequencyHz);
        Assert.Equal(track.Id, reopened.Observe(Odd(9_123_000, 2))!.Track.Id);
    }

    [Fact]
    public void Simulated_signals_and_the_noise_floor_are_not_tracked()
    {
        var tracker = new SignalTracker(null);
        Assert.Null(tracker.Observe(Odd(9_123_000, 1) with { Source = SimulatedStream.Name }));
        Assert.Empty(tracker.All);
    }
}
