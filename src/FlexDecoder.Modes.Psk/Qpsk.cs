using System.Numerics;

namespace FlexDecoder.Modes.Psk;

/// <summary>
/// The QPSK31 convolutional code, from the ARRL PSK31 specification (P. Martinez G3PLX, section
/// 4): each phase change sent is set by a run of five Varicode bits, oldest on the left, newest
/// entering on the right, through a table of the 32 runs. Idle zeros give 180° reversals as in
/// BPSK and a steady carrier (ones) gives 0°.
/// </summary>
public static class Qpsk
{
    public const int Span = 5;
    public const int States = 16;

    /// <summary>Phase change in quarter turns (0: 0°, 1: +90°, 2: 180°, 3: −90°) for each run, as the table gives it.</summary>
    public static readonly int[] PhaseQuarters = BuildTable();

    /// <summary>Delay before a decoded bit is output: 25 bits, as the specification's decoder.</summary>
    public const int DecisionDelay = 25;

    /// <summary>Phase changes, in quarter turns, for a bit stream (the shift register starts at zeros).</summary>
    public static IEnumerable<int> PhaseChanges(IEnumerable<bool> bits)
    {
        var window = 0;
        foreach (var b in bits)
        {
            window = ((window << 1) | (b ? 1 : 0)) & 31;
            yield return PhaseQuarters[window];
        }
    }

    private static int[] BuildTable()
    {
        // Rows of the specification's table: run, phase.
        (string Run, int Degrees)[] rows =
        [
            ("00000", 180), ("01000", 0), ("10000", 90), ("11000", -90),
            ("00001", 90), ("01001", -90), ("10001", 180), ("11001", 0),
            ("00010", -90), ("01010", 90), ("10010", 0), ("11010", 180),
            ("00011", 0), ("01011", 180), ("10011", -90), ("11011", 90),
            ("00100", -90), ("01100", 90), ("10100", 0), ("11100", 180),
            ("00101", 0), ("01101", 180), ("10101", -90), ("11101", 90),
            ("00110", 180), ("01110", 0), ("10110", 90), ("11110", -90),
            ("00111", 90), ("01111", -90), ("10111", 180), ("11111", 0),
        ];
        var table = new int[32];
        foreach (var (run, degrees) in rows)
        {
            table[Convert.ToInt32(run, 2)] = ((degrees / 90) + 4) % 4;
        }

        return table;
    }
}

/// <summary>
/// Streaming Viterbi decoder for the QPSK31 code: 16 states (the last four bits), each new
/// differential phasor scored against the phase change every branch expects, a bit output
/// <see cref="Qpsk.DecisionDelay"/> symbols after it was received.
/// </summary>
public sealed class QpskViterbi
{
    private static readonly Complex[] Rotations = [Complex.One, Complex.ImaginaryOne, -Complex.One, -Complex.ImaginaryOne];

    private readonly bool _inverted;
    private double[] _metric = new double[Qpsk.States];
    private double[] _next = new double[Qpsk.States];
    private ulong[] _paths = new ulong[Qpsk.States];
    private ulong[] _nextPaths = new ulong[Qpsk.States];
    private long _count;

    /// <param name="inverted">Decode the mirror image (the transmitter on the other sideband).</param>
    public QpskViterbi(bool inverted = false) => _inverted = inverted;

    /// <summary>
    /// How well the code explains the recent symbols, −1…1: the mean, over about 30 symbols, of
    /// the best path's metric gain relative to the received step's size.
    /// </summary>
    public double Fit { get; private set; } = NoiseFit;

    /// <summary>About what <see cref="Fit"/> is on noise: where it starts.</summary>
    private const double NoiseFit = 0.4;

    /// <summary>
    /// Adds the symbol-to-symbol phasor (this symbol times the conjugate of the last); returns the
    /// bit decided <see cref="Qpsk.DecisionDelay"/> symbols ago, once that many have arrived.
    /// </summary>
    public bool? Add(Complex step)
    {
        if (_inverted)
        {
            step = Complex.Conjugate(step);
        }

        var size = step.Magnitude;
        Span<double> score = stackalloc double[4];
        for (var q = 0; q < 4; q++)
        {
            // Correlation with the expected rotation: Re(step · e^(−jqπ/2)).
            var r = Rotations[q];
            score[q] = (step.Real * r.Real) + (step.Imaginary * r.Imaginary);
        }

        Array.Fill(_next, double.NegativeInfinity);
        for (var s = 0; s < Qpsk.States; s++)
        {
            for (var b = 0; b < 2; b++)
            {
                var run = (s << 1) | b;
                var to = run & (Qpsk.States - 1);
                var m = _metric[s] + score[Qpsk.PhaseQuarters[run]];
                if (m > _next[to])
                {
                    _next[to] = m;
                    _nextPaths[to] = (_paths[s] << 1) | (uint)b;
                }
            }
        }

        (_metric, _next) = (_next, _metric);
        (_paths, _nextPaths) = (_nextPaths, _paths);
        var best = 0;
        for (var s = 1; s < Qpsk.States; s++)
        {
            if (_metric[s] > _metric[best])
            {
                best = s;
            }
        }

        // Keep the metrics small: only differences matter.
        var top = _metric[best];
        for (var s = 0; s < Qpsk.States; s++)
        {
            _metric[s] -= top;
        }

        // The best path's gain this step (the metrics were zeroed at its top last time): the
        // full step size when the code explains the symbols, less when it does not.
        if (size > 0)
        {
            Fit += 0.03 * ((top / size) - Fit);
        }

        _count++;
        return _count > Qpsk.DecisionDelay ? ((_paths[best] >> Qpsk.DecisionDelay) & 1) == 1 : null;
    }

    public void Reset()
    {
        Array.Clear(_metric);
        Array.Clear(_paths);
        _count = 0;
        Fit = NoiseFit;
    }
}
