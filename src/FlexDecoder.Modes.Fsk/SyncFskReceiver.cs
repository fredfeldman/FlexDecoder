using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Fsk;

/// <summary>
/// Baseband I/Q to synchronous FSK symbols, for SITOR-B (NAVTEX) and DSC: 100 Bd, 170 Hz shift.
/// The tones are found and followed (AFC) from an averaged spectrum, so a transmitter or dial a
/// little off frequency still lands in the filters.
/// </summary>
public sealed class SyncFskReceiver
{
    /// <summary>How long the spectrum is averaged before each AFC decision.</summary>
    private const double AfcSeconds = 2;

    /// <summary>The weaker tone must stand this far over the noise before the AFC moves.</summary>
    private const double AfcMinimumDb = 9;

    private readonly FskDemodulator _demodulator;
    private readonly FskSymbolSync _sync;
    private readonly FskToneEstimator _estimator;
    /// <summary>The demodulator moves to a measured shift only when it differs by more than this.</summary>
    private const double ShiftChangeHz = 15;

    private readonly double _afcSearchHz;
    private readonly IReadOnlyList<double> _shifts;
    private readonly List<float> _soft = [];
    private long _samplesSinceAfc;

    /// <param name="shifts">
    /// Shifts the AFC may choose between, Hz (SITOR-B broadcasts use 170, 200 or 400 Hz); by
    /// default only <paramref name="shiftHz"/>.
    /// </param>
    public SyncFskReceiver(double sampleRate, double baud = 100, double shiftHz = 170, double afcSearchHz = 120, IReadOnlyList<double>? shifts = null)
    {
        _demodulator = new FskDemodulator(sampleRate, baud, shiftHz);
        _sync = new FskSymbolSync(sampleRate / baud);
        _estimator = new FskToneEstimator(sampleRate, 2.5);
        _afcSearchHz = afcSearchHz;
        _shifts = shifts is { Count: > 0 } ? shifts : [shiftHz];
    }

    /// <summary>The shift the demodulator is set to, Hz.</summary>
    public double ShiftHz => _demodulator.ShiftHz;

    public double SampleRate => _demodulator.SampleRate;

    public double Baud => _demodulator.Baud;

    /// <summary>Where the AFC has put the tone centre, Hz from the channel frequency.</summary>
    public double CentreHz => _demodulator.CentreHz;

    /// <summary>Last measured weaker-tone level over the noise, dB; null before the first measurement.</summary>
    public double? ToneDb { get; private set; }

    /// <summary>Input samples so far.</summary>
    public long Samples => _sync.Samples;

    /// <summary>Demodulates I/Q and appends the symbols found to <paramref name="symbols"/>.</summary>
    public void Process(ReadOnlySpan<float> iq, List<FskSymbol> symbols)
    {
        _estimator.Add(iq);
        _samplesSinceAfc += iq.Length / 2;
        if (_samplesSinceAfc >= AfcSeconds * SampleRate)
        {
            _samplesSinceAfc = 0;
            if (_estimator.Estimate(_shifts, _afcSearchHz) is { } tones)
            {
                ToneDb = tones.WeakerToneDb;
                var shift = _shifts.Count == 1 || Math.Abs(tones.ShiftHz - _demodulator.ShiftHz) <= ShiftChangeHz
                    ? _demodulator.ShiftHz
                    : _shifts.MinBy(s => Math.Abs(s - tones.ShiftHz));
                if (tones.WeakerToneDb >= AfcMinimumDb && (Math.Abs(tones.CentreHz - _demodulator.CentreHz) > 2 || shift != _demodulator.ShiftHz))
                {
                    _demodulator.Tune(tones.CentreHz, shift);
                }
            }

            _estimator.Reset();
        }

        _soft.Clear();
        _demodulator.Process(iq, _soft);
        _sync.Process(_soft, symbols);
    }
}
