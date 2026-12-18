using Xunit.Abstractions;

namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>
/// Stage 3 sensitivity: FEC Blocks of a PLP filling an 8K SP4_2 subframe decoded against white
/// noise across the sampled band at 6.912 MS/s (the signal fills 5.83 MHz of it, so the in-band
/// SNR is 0.7 dB higher), on a flat channel, with the receiver's own channel estimate.
/// </summary>
public sealed class PlpSensitivityTests(ITestOutputHelper output)
{
    private static readonly (int FecType, int Mod, int Cod, string Name)[] Cases =
    [
        (0, 0, 2, "QPSK 4/15 16K BCH"),
        (1, 0, 5, "QPSK 7/15 64K BCH"),
        (0, 1, 6, "16QAM 8/15 16K BCH"),
        (1, 2, 8, "64QAM 10/15 64K BCH"),
        (1, 3, 9, "256QAM 11/15 64K BCH"),
    ];

    // Measured (2 frames, every block clean from): QPSK 4/15 16K and QPSK 7/15 64K 4 dB (set by
    // L1-Detail, the PLP itself has margin), 16QAM 8/15 16K 8 dB, 64QAM 10/15 64K 14 dB,
    // 256QAM 11/15 64K 20 dB: about 2-3 dB from the A/322 AWGN figures, the cost of max-log
    // demapping and the receiver's own channel and noise estimates. Checked here 1 dB above.
    [Theory]
    [InlineData(1, 0, 5, 5.0)]
    [InlineData(0, 1, 6, 9.0)]
    [InlineData(1, 2, 8, 15.0)]
    [InlineData(1, 3, 9, 21.0)]
    public void Plp_decodes_just_above_its_measured_threshold(int fecType, int mod, int cod, double snrDb)
    {
        var run = PlpFrames.Run(PlpFrames.Single(0, fecType, mod, cod, symbols: 24), 2, seed: 900 + mod, snrDb: snrDb);
        Assert.Equal(0, run.LostFrames);
        Assert.True(run.Blocks > 0 && run.FailedBlocks == 0, run.PerPlp);
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sensitivity_curve()
    {
        foreach (var (fec, mod, cod, name) in Cases)
        {
            output.WriteLine(name);
            for (double snr = 2; snr <= 30; snr += 1)
            {
                var run = PlpFrames.Run(PlpFrames.Single(0, fec, mod, cod, symbols: 24), 2, seed: 500 + (int)snr, snrDb: snr);
                output.WriteLine($"{snr,5:0.0} dB: {run.FailedBlocks,3}/{run.Blocks,3} blocks failed, {run.LostFrames} frames lost");
                if (run.Blocks > 0 && run.FailedBlocks == 0 && run.LostFrames == 0)
                    break;
            }
        }
    }

    // Measured (3 frames; the SLS PLP beside a 16QAM 8/15 LLS PLP): every SLS package from 8 dB
    // with the SLS PLP at 16QAM 8/15 (most from 7 dB), and from 14 dB at 64QAM 10/15.
    [Theory]
    [InlineData(1, 6, 9.0)]
    [InlineData(2, 8, 15.0)]
    public void Sls_comes_through_just_above_its_measured_threshold(int mod, int cod, double snrDb)
    {
        var run = PlpFrames.Run(PlpFrames.Services(mod, cod), 3, seed: 800 + mod, snrDb: snrDb);
        Assert.Equal(0, run.FailedBlocks);
        Assert.NotEmpty(run.Sls);
        Assert.All(run.Sls, r => Assert.Empty(r.Signaling.Errors));
        Assert.Contains(run.Mmt, r => r.State.Mpt is not null && r.State.Signaling.Usbd is not null);
        Assert.All(run.Mmt, r => Assert.Empty(r.State.Signaling.Errors));
    }

    [Fact]
    [Trait("Category", "Sweep")]
    public void Sls_sensitivity_curve()
    {
        foreach (var (mod, cod, name) in new[] { (1, 6, "16QAM 8/15 16K BCH"), (2, 8, "64QAM 10/15 16K BCH") })
        {
            output.WriteLine("SLS PLP " + name);
            for (double snr = 4; snr <= 24; snr += 1)
            {
                var run = PlpFrames.Run(PlpFrames.Services(mod, cod), 3, seed: 700 + (int)snr, snrDb: snr);
                output.WriteLine($"{snr,5:0.0} dB: {run.FailedBlocks,3}/{run.Blocks,3} blocks failed, {run.Sls.Count} SLS packages, {run.Mmt.Count(m => m.Changed)} MMTP SLS updates, {run.LostFrames} frames lost");
                if (run.Blocks > 0 && run.FailedBlocks == 0 && run.LostFrames == 0)
                    break;
            }
        }
    }
}
