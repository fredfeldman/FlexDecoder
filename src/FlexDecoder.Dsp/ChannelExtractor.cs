namespace FlexDecoder.Dsp;

/// <summary>
/// Cuts one HFDL channel out of a wideband I/Q stream: shifts it to 0 Hz, low-pass filters
/// and decimates to a low rate for the demodulator.
/// </summary>
/// <remarks>
/// HFDL frequencies are given as the USB carrier ("dial") frequency; the signal itself sits
/// about <see cref="HfdlCarrierOffsetHz"/> above it. The extractor centres on dial + offset,
/// so the HFDL signal ends up centred on 0 Hz. Verify the offset against ICAO Doc 9741.
/// </remarks>
public sealed class ChannelExtractor
{
    /// <summary>Offset of the HFDL signal centre above the published (USB dial) frequency.</summary>
    public const double HfdlCarrierOffsetHz = 1440;

    /// <summary>Channel output rate aimed for: comfortably above the 1800 Bd symbol rate.</summary>
    public const double TargetOutputRate = 12_000;

    /// <summary>One-sided bandwidth kept: the HFDL signal is about ±1.2 kHz wide.</summary>
    public const double PassbandHalfWidthHz = 1_500;

    private readonly Nco _nco;
    private readonly ComplexFirDecimator _decimator;
    private float[] _scratch = [];

    /// <summary>Extracts an HFDL channel, given its published (USB dial) frequency.</summary>
    /// <param name="inputRate">Wideband I/Q rate, Hz.</param>
    /// <param name="inputCenterHz">Centre frequency of the wideband stream, Hz.</param>
    /// <param name="channelDialHz">HFDL channel's published (USB dial) frequency, Hz.</param>
    public ChannelExtractor(double inputRate, double inputCenterHz, double channelDialHz)
        : this(inputRate, inputCenterHz, channelDialHz, HfdlCarrierOffsetHz, PassbandHalfWidthHz, TargetOutputRate)
    {
    }

    /// <summary>
    /// Extracts any signal: the band <paramref name="signalOffsetHz"/> ± <paramref name="passbandHalfWidthHz"/>
    /// above <paramref name="channelDialHz"/> is moved to 0 Hz and decimated to about <paramref name="targetOutputRate"/>.
    /// </summary>
    public ChannelExtractor(double inputRate, double inputCenterHz, double channelDialHz, double signalOffsetHz,
        double passbandHalfWidthHz, double targetOutputRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(passbandHalfWidthHz);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetOutputRate);

        ChannelDialHz = channelDialHz;
        OffsetHz = channelDialHz + signalOffsetHz - inputCenterHz;
        if (Math.Abs(OffsetHz) + passbandHalfWidthHz > inputRate / 2)
        {
            throw new ArgumentOutOfRangeException(nameof(channelDialHz),
                $"Channel {channelDialHz / 1e3:F1} kHz is outside the {inputRate / 1e3:F0} kHz wide stream centred on {inputCenterHz / 1e3:F1} kHz.");
        }

        var decimation = Math.Max(1, (int)Math.Round(inputRate / targetOutputRate));
        OutputRate = inputRate / decimation;
        if (passbandHalfWidthHz >= OutputRate / 2)
        {
            throw new ArgumentOutOfRangeException(nameof(passbandHalfWidthHz),
                $"A ±{passbandHalfWidthHz:F0} Hz passband does not fit in a {OutputRate:F0} Hz output rate.");
        }

        // Pass the passband, reach the stopband by half the output rate (where aliases would land).
        var cutoffHz = (passbandHalfWidthHz + (OutputRate / 2)) / 2;
        var transitionHz = (OutputRate / 2) - passbandHalfWidthHz;
        var taps = FirDesign.LowPass(FirDesign.TapsForTransition(transitionHz / inputRate), cutoffHz / inputRate);

        _nco = new Nco(OffsetHz, inputRate);
        _decimator = new ComplexFirDecimator(taps, decimation);
    }

    /// <summary>The channel's dial (USB carrier) frequency, Hz.</summary>
    public double ChannelDialHz { get; }

    /// <summary>How far the channel centre is from the wideband centre, Hz.</summary>
    public double OffsetHz { get; }

    public double OutputRate { get; }

    public int TapCount => _decimator.TapCount;

    /// <summary>Processes wideband interleaved I/Q and returns the channel's I/Q at <see cref="OutputRate"/>.</summary>
    public float[] Process(ReadOnlySpan<float> wideband)
    {
        if (_scratch.Length < wideband.Length)
        {
            _scratch = new float[wideband.Length];
        }

        var mixed = _scratch.AsSpan(0, wideband.Length);
        _nco.MixDown(wideband, mixed);

        var output = new float[_decimator.OutputCountFor(wideband.Length / 2) * 2];
        var written = _decimator.Process(mixed, output);
        return written * 2 == output.Length ? output : output[..(written * 2)];
    }
}
