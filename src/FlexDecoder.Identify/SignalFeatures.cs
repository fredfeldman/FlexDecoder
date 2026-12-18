namespace FlexDecoder.Identify;

/// <summary>A periodic component found in a measurement: its frequency and how far it stands out.</summary>
/// <param name="Value">Frequency (or period) found.</param>
/// <param name="StrengthDb">Height of the line above the median of its neighbourhood, dB.</param>
public sealed record SpectralLine(double Value, double StrengthDb)
{
    /// <summary>Strong enough to trust (about 10 dB over the surrounding spectrum).</summary>
    public bool Clear => StrengthDb >= 10;
}

/// <summary>A period at which the signal repeats (a peak of its autocorrelation).</summary>
/// <param name="Ms">Period, ms.</param>
/// <param name="Strength">Correlation at that lag above its neighbourhood (0–1).</param>
public sealed record RepeatPeriod(double Ms, double Strength);

/// <summary>
/// What the identifier measured on a few seconds of one signal. Frequencies are relative to
/// the signal centre unless named otherwise.
/// </summary>
/// <param name="CentreHz">Absolute centre (power centroid), Hz.</param>
/// <param name="BandwidthHz">Bandwidth holding 99 % of the signal power.</param>
/// <param name="Bandwidth20DbHz">Width between the points 20 dB below the peak.</param>
/// <param name="SnrDb">Signal power over the noise in <see cref="BandwidthHz"/>.</param>
/// <param name="Peaks">Spectral peaks standing well clear of the rest, relative to the centre, Hz.</param>
/// <param name="EnvelopeCv">Short-term envelope variation (standard deviation over mean, noise removed) while on.</param>
/// <param name="DutyCycle">Fraction of the time the signal is on.</param>
/// <param name="Bursts">Number of separate bursts seen.</param>
/// <param name="BurstSeconds">Median burst length, if there are breaks.</param>
/// <param name="BurstPeriodSeconds">Median time from one burst start to the next.</param>
/// <param name="EnvelopeRate">Strongest line in the spectrum of |x|², or for signals over 300 Hz wide of |Δx|² when
/// that is stronger: the symbol rate of filtered PSK.</param>
/// <param name="FrequencyRate">Strongest line in the spectrum of the frequency changes: the symbol rate of FSK.</param>
/// <param name="PskOrder">Lowest power m (2, 4, 8) at which x^m shows a carrier line, if any.</param>
/// <param name="PskOrderStrengthDb">Height of that line.</param>
/// <param name="FrequencyLevels">Distinct frequencies the signal dwells on (2 for FSK, 8 for ALE, 1 for PSK).</param>
/// <param name="LevelSpacingHz">Median spacing of those frequencies.</param>
/// <param name="LevelSharpness">How much of the time is spent close to a level (1 = only on levels).</param>
/// <param name="FrequencySpreadHz">Standard deviation of the instantaneous frequency.</param>
/// <param name="Repeat">A pattern repeating in the signal (frame sync, OFDM guard interval, picture lines): period in ms.</param>
/// <param name="RepeatStrength">Correlation at that period above its neighbourhood (0–1).</param>
/// <param name="Seconds">Length analysed.</param>
/// <param name="CombSpacingHz">Spacing of an evenly spaced row of tones in the spectrum (parallel-tone modems, FSK pairs).</param>
/// <param name="CombStrength">How clearly the spectrum repeats at that spacing (0–1).</param>
/// <param name="CombTones">Tones standing on that grid.</param>
/// <param name="Syllabic">Variation of the power over 50 ms frames, less what noise explains: high for speech
/// (syllables and pauses), near 0 for noise and steady digital signals.</param>
/// <param name="SteadyToneFraction">Share of the power in tones that never change (birdies, spurs, carriers).</param>
/// <param name="SteadyTones">Number of such tones.</param>
/// <param name="Cumulant42">Normalised fourth-order cumulant C42/C21² of the signal with the noise removed, median of
/// short blocks: −1 constant envelope, −2 BPSK, about 0 OFDM and noise-like signals, above 0 speech and impulses.</param>
/// <param name="Repeats">Every distinct repeat period found (the ACF peaks), strongest first, at most four. A multiple
/// of a shorter period is listed only when it is clearly stronger than that period, as when a header repeats less
/// often than the frames around it. <see cref="Repeat"/> is the first of these.</param>
/// <param name="TonesAtOnce">For a row of tones (<see cref="CombSpacingHz"/>, three or more): how many sound at once,
/// on average by power: near 1 for MFSK (one tone at a time), more for a chord or parallel tones. Null without a row
/// or with too little signal.</param>
public sealed record SignalFeatures(
    double CentreHz,
    double BandwidthHz,
    double Bandwidth20DbHz,
    double SnrDb,
    IReadOnlyList<double> Peaks,
    double EnvelopeCv,
    double DutyCycle,
    int Bursts,
    double? BurstSeconds,
    double? BurstPeriodSeconds,
    SpectralLine? EnvelopeRate,
    SpectralLine? FrequencyRate,
    int? PskOrder,
    double PskOrderStrengthDb,
    int FrequencyLevels,
    double? LevelSpacingHz,
    double LevelSharpness,
    double FrequencySpreadHz,
    double? Repeat,
    double RepeatStrength,
    double Seconds,
    double? CombSpacingHz = null,
    double CombStrength = 0,
    int CombTones = 0,
    double Syllabic = 0,
    double SteadyToneFraction = 0,
    int SteadyTones = 0,
    double? Cumulant42 = null,
    IReadOnlyList<RepeatPeriod>? Repeats = null,
    double? TonesAtOnce = null)
{
    /// <summary><see cref="Repeats"/>, or an empty list.</summary>
    public IReadOnlyList<RepeatPeriod> RepeatPeriods => Repeats ?? [];
}
