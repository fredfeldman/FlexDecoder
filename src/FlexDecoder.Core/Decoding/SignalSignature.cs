namespace FlexDecoder.Core.Decoding;

/// <summary>How a signal is modulated, as far as the identifier can tell from outside.</summary>
public enum Modulation
{
    /// <summary>Two-tone frequency shift keying.</summary>
    Fsk,

    /// <summary>Frequency shift keying with more than two tones.</summary>
    Mfsk,

    /// <summary>Phase shift keying on one carrier.</summary>
    Psk,

    /// <summary>A continuously varying frequency (FM sub-carrier picture modes).</summary>
    Fm,

    /// <summary>A tone keyed on and off (CW).</summary>
    Ook,

    /// <summary>Many carriers at once.</summary>
    Ofdm,

    /// <summary>A few to a few dozen PSK tones side by side, without a cyclic prefix (Link-11 CLEW, PACTOR-II/III).</summary>
    ParallelTone,

    /// <summary>Speech or other analogue audio (SSB).</summary>
    Analog,

    /// <summary>An unmodulated carrier.</summary>
    Carrier,

    /// <summary>Band-limited noise with no structure (atmospherics, power lines, switching supplies).</summary>
    Noise,
    /// <summary>
    /// Swept radar and sounders (FMCW, as most over-the-horizon radar): a constant-envelope sweep
    /// across a band far wider than its repeat rate of tens of sweeps a second.
    /// </summary>
    RadarSweep,
    /// <summary>
    /// Pulsed radar and sounders (plain, chirped/FMOP or phase-coded pulses; ionosondes): coherent
    /// pulses repeating tens to hundreds of times a second, far wider than that rate.
    /// </summary>
    RadarPulse,
}

/// <summary>Whether the signal is on all the time or comes in bursts.</summary>
public enum SignalTiming
{
    Any,
    Continuous,
    Bursty,
}

/// <summary>An inclusive range; either end may be open.</summary>
public sealed record ValueRange(double Min, double Max)
{
    public bool Contains(double value) => value >= Min && value <= Max;

    public override string ToString() => Min == Max ? $"{Min:0.##}" : $"{Min:0.##}–{Max:0.##}";
}

/// <summary>
/// What one type of signal looks like, for the signal identifier. Anything left null is not
/// checked. Modes bring their own (see <see cref="IDecoderMode.Signatures"/>); signals with no
/// decoder are bundled with the identifier.
/// </summary>
/// <param name="Id">Stable identifier, e.g. "navtex", "stanag4285".</param>
/// <param name="ModeId">Decoder that handles it, if any (an <see cref="IDecoderMode.Id"/>).</param>
/// <param name="BandwidthHz">Occupied bandwidth (99 % power).</param>
/// <param name="SymbolRates">Symbol rates, baud.</param>
/// <param name="ShiftHz">FSK shift (2-FSK), Hz.</param>
/// <param name="Tones">Number of tones (M-FSK).</param>
/// <param name="ToneSpacingHz">Spacing of the tones (M-FSK), Hz.</param>
/// <param name="PskOrder">Possible PSK orders (2, 4, 8).</param>
/// <param name="BurstSeconds">Typical burst length, for bursty signals.</param>
/// <param name="RepeatMs">A pattern in the signal that repeats with this period (frame sync), ms.</param>
/// <param name="FrequenciesKhz">Frequencies it is often found on, signal centre, kHz.</param>
/// <param name="Notes">One line for the user.</param>
/// <param name="AlsoRepeatMs">Further periods the signal also repeats at, beyond <paramref name="RepeatMs"/>: signals
/// with two structures, such as a header and a body (STANAG 4415: 200 and 66.66 ms), ms.</param>
public sealed record SignalSignature(
    string Id,
    string Name,
    string? ModeId,
    ModeCategory Category,
    Modulation Modulation,
    ValueRange BandwidthHz,
    double[]? SymbolRates = null,
    double[]? ShiftHz = null,
    int? Tones = null,
    double? ToneSpacingHz = null,
    int[]? PskOrder = null,
    SignalTiming Timing = SignalTiming.Any,
    ValueRange? BurstSeconds = null,
    double? RepeatMs = null,
    double[]? FrequenciesKhz = null,
    string? Notes = null,
    double[]? AlsoRepeatMs = null);
