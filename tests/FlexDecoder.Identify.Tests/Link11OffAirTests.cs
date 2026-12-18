namespace FlexDecoder.Identify.Tests;

/// <summary>
/// A Link-11 CLEW net off air (dial 11016.02 kHz USB, 75 frames/s): short polls and replies, so the
/// data tones are on a third of the time. Its frame-rate line is lost among the 14 data tones' beats
/// and the polling rhythm, and its row of tones was read by the gaps between the 605 Hz tone, the
/// data block and the 2915 Hz tone (330 Hz, 6 tones).
/// </summary>
public sealed class Link11OffAirTests
{
    private static readonly Lazy<Identification> Result = new(() =>
    {
        var capture = CaptureRecording.Load(Path.Combine(AppContext.BaseDirectory, "Data", "link11-11016kHz.sigmf-meta"));
        return new Harness().Identifier.Identify(capture, 11_016_000, 11_018_500, probe: false);
    });

    [Fact]
    public void Its_frame_rate_is_read_from_the_preamble()
    {
        Assert.Equal(75, Result.Value.Link11!.FrameRate);
        Assert.Equal(75, Result.Value.Features.EnvelopeRate!.Value);
    }

    [Fact]
    public void Its_row_is_all_14_data_tones_110_hz_apart()
    {
        var f = Result.Value.Features;
        Assert.InRange(f.CombSpacingHz ?? 0, 108, 112);
        Assert.Equal(14, f.CombTones);
    }

    [Fact]
    public void It_is_Link_11_on_its_features_too()
    {
        var best = Result.Value.Best!;
        Assert.Equal(SignalIdentifier.Link11ClewId, best.Signature.Id);
        Assert.True(best.Match >= 0.6, $"match {best.Match:0.00}");
    }
}
