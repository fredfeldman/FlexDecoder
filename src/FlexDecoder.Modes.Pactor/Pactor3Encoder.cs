namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// How the 32 bits of a variable packet header are put on tones 5 and 12. The description says
/// only that the headers are "sent alternately on tones 5 and 12", so every reading is tried.
/// </summary>
public enum Pactor3HeaderSplit
{
    /// <summary>First 16 bits on tone 5, last 16 on tone 12, 16 symbols each.</summary>
    HalvesAB,

    /// <summary>First 16 bits on tone 12, last 16 on tone 5.</summary>
    HalvesBA,

    /// <summary>Bits taken in turn: tone 5, tone 12, tone 5 …; 16 symbols each.</summary>
    AlternateAB,

    /// <summary>Bits taken in turn starting on tone 12.</summary>
    AlternateBA,

    /// <summary>All 32 bits on each of the two tones (32 symbols).</summary>
    SameOnBoth,

    /// <summary>All 32 bits on tone 5 only.</summary>
    OnlyA,

    /// <summary>All 32 bits on tone 12 only.</summary>
    OnlyB,
}

/// <summary>A reading of the header layout: split, bit order, and whether a phase change means 1.</summary>
public readonly record struct Pactor3HeaderLayout(Pactor3HeaderSplit Split, bool LsbFirst, bool ChangeIsOne)
{
    public static Pactor3HeaderLayout Default { get; } = new(Pactor3HeaderSplit.HalvesAB, false, true);

    public static IReadOnlyList<Pactor3HeaderLayout> All { get; } =
        [.. from s in Enum.GetValues<Pactor3HeaderSplit>() from l in new[] { false, true } from c in new[] { true, false } select new Pactor3HeaderLayout(s, l, c)];

    /// <summary>Header symbols per tone.</summary>
    public int Symbols => Split is Pactor3HeaderSplit.SameOnBoth or Pactor3HeaderSplit.OnlyA or Pactor3HeaderSplit.OnlyB ? 32 : 16;

    /// <summary>Bit <paramref name="i"/> (0 = first sent) of a 32-bit code.</summary>
    public bool Bit(uint code, int i) => ((code >> (LsbFirst ? i : 31 - i)) & 1) != 0;

    /// <summary>Bit <paramref name="i"/> (0 = first sent) of a 16-bit code.</summary>
    public bool Bit(ushort code, int i) => ((code >> (LsbFirst ? i : 15 - i)) & 1) != 0;

    /// <summary>
    /// Code bit i (0 = first sent) as a soft value from the two tones' soft "phase changed"
    /// values (positive = changed): positive means 1.
    /// </summary>
    public double Soft(ReadOnlySpan<double> a, ReadOnlySpan<double> b, int i)
    {
        var change = Split switch
        {
            Pactor3HeaderSplit.HalvesAB => i < 16 ? a[i] : b[i - 16],
            Pactor3HeaderSplit.HalvesBA => i < 16 ? b[i] : a[i - 16],
            Pactor3HeaderSplit.AlternateAB => (i & 1) == 0 ? a[i / 2] : b[i / 2],
            Pactor3HeaderSplit.AlternateBA => (i & 1) == 0 ? b[i / 2] : a[i / 2],
            Pactor3HeaderSplit.SameOnBoth => a[i] + b[i],
            Pactor3HeaderSplit.OnlyA => a[i],
            _ => b[i],
        };
        return ChangeIsOne ? change : -change;
    }

    /// <summary>The "phase changed" sequences for tones 5 and 12 (null where a tone carries no header).</summary>
    public (bool[]? A, bool[]? B) Changes(uint code)
    {
        var n = Symbols;
        var a = Split == Pactor3HeaderSplit.OnlyB ? null : new bool[n];
        var b = Split == Pactor3HeaderSplit.OnlyA ? null : new bool[n];
        for (var i = 0; i < 32; i++)
        {
            var change = Bit(code, i) == ChangeIsOne;
            switch (Split)
            {
                case Pactor3HeaderSplit.HalvesAB: (i < 16 ? a! : b!)[i % 16] = change; break;
                case Pactor3HeaderSplit.HalvesBA: (i < 16 ? b! : a!)[i % 16] = change; break;
                case Pactor3HeaderSplit.AlternateAB: ((i & 1) == 0 ? a! : b!)[i / 2] = change; break;
                case Pactor3HeaderSplit.AlternateBA: ((i & 1) == 0 ? b! : a!)[i / 2] = change; break;
                case Pactor3HeaderSplit.SameOnBoth: a![i] = change; b![i] = change; break;
                case Pactor3HeaderSplit.OnlyA: a![i] = change; break;
                default: b![i] = change; break;
            }
        }

        return (a, b);
    }

    public override string ToString() =>
        $"{Split}, {(LsbFirst ? "LSB" : "MSB")} first, phase change = {(ChangeIsOne ? 1 : 0)}";
}

/// <summary>
/// Generates PACTOR-III as the description gives it, for tests and the simulator: tones on the
/// 120 Hz grid, 100 Bd differential PSK, a 10 ms phase reference before every packet and control
/// signal, the published headers. What it does not give is made up and marked: the header layout
/// (a parameter), the packet length (0.96 s and 3.46 s, leaving PACTOR-I's 0.29 s gap), user data
/// (random symbols) and the control-signal codes (six arbitrary 20-bit patterns).
/// </summary>
public static class Pactor3Encoder
{
    public const double ShortPacketSeconds = 0.96;

    public const double LongPacketSeconds = 3.46;

    /// <summary>Stand-ins: the real control-signal codes are in the unpublished PACTOR-II description.</summary>
    private static readonly uint[] ControlCodes = [0x4D5B2, 0xAB2C4, 0x34B9D, 0xD2C71, 0x8E1F3, 0x57A0E];

    /// <summary>One packet at speed level <paramref name="level"/>, starting at <paramref name="start"/> s.</summary>
    public static void Packet(Pactor3Air air, double start, int level, bool request = false, bool longCycle = false,
        Pactor3HeaderLayout? layout = null, Random? random = null, double amplitude = 1)
    {
        var l = layout ?? Pactor3HeaderLayout.Default;
        random ??= new Random(level);
        var tones = Pactor3Protocol.ToneSets[level];
        var symbols = (int)Math.Round((longCycle ? LongPacketSeconds : ShortPacketSeconds) * Pactor3Protocol.SymbolRate);
        var (a, b) = l.Changes(Pactor3Protocol.VariableHeaders[Pactor3Protocol.HeaderIndex(request, level, longCycle)]);
        var phases = new Dictionary<int, int[]>();
        var other = 0;
        foreach (var tone in tones)
        {
            var p = new int[symbols];
            bool[]? header = tone == Pactor3Protocol.HeaderToneA ? a : tone == Pactor3Protocol.HeaderToneB ? b : null;
            if (header is null && tone != Pactor3Protocol.HeaderToneA && tone != Pactor3Protocol.HeaderToneB)
            {
                // Assumed: the constant headers in table order on the other tones, low tone first.
                var code = Pactor3Protocol.ConstantHeaders[other++ % Pactor3Protocol.ConstantHeaders.Count];
                header = [.. Enumerable.Range(0, 16).Select(i => l.Bit(code, i) == l.ChangeIsOne)];
            }

            for (var n = 1; n < symbols; n++)
            {
                int step;
                if (header is not null && n - 1 < header.Length)
                {
                    step = header[n - 1] ? 2 : 0;
                }
                else
                {
                    step = Pactor3Protocol.IsDqpsk(level) ? random.Next(4) : 2 * random.Next(2);
                }

                p[n] = (p[n - 1] + step) & 3;
            }

            phases[tone] = p;
        }

        air.Add(start, phases, amplitude);
    }

    /// <summary>A control signal (stand-in code <paramref name="index"/>) on tones 5 and 12, DBPSK.</summary>
    public static void Control(Pactor3Air air, double start, int index, double amplitude = 1)
    {
        var p = new int[21];
        for (var n = 1; n < p.Length; n++)
        {
            p[n] = (p[n - 1] + ((((ControlCodes[index] >> (20 - n)) & 1) != 0) ? 2 : 0)) & 3;
        }

        air.Add(start, new Dictionary<int, int[]> { [Pactor3Protocol.HeaderToneA] = p, [Pactor3Protocol.HeaderToneB] = (int[])p.Clone() }, amplitude);
    }

    /// <summary>
    /// An ARQ exchange: one packet per cycle at the given speed levels, each answered by a control
    /// signal from the other station (weaker by <paramref name="otherAmplitude"/>).
    /// </summary>
    public static Pactor3Air Link(IReadOnlyList<int> levels, bool longCycle = false, IReadOnlyCollection<int>? requests = null,
        Pactor3HeaderLayout? layout = null, double otherAmplitude = 0.6, int seed = 1)
    {
        var air = new Pactor3Air();
        var random = new Random(seed);
        var cycle = longCycle ? Pactor3Protocol.LongCycleSeconds : Pactor3Protocol.ShortCycleSeconds;
        var packet = longCycle ? LongPacketSeconds : ShortPacketSeconds;
        var t = 0.3;
        for (var i = 0; i < levels.Count; i++, t += cycle)
        {
            Packet(air, t, levels[i], requests?.Contains(i) == true, longCycle, layout, random);
            Control(air, t + packet + 0.04, i % 2, otherAmplitude);
        }

        air.End = t + 0.3;
        return air;
    }
}

/// <summary>PACTOR-III bursts on a time line, rendered as complex baseband centred on the signal's centre (1500 Hz audio).</summary>
public sealed class Pactor3Air
{
    private readonly List<(double Start, Dictionary<int, int[]> Phases, double Amplitude)> _bursts = [];

    private readonly List<(int Tone, double From, double To)> _fades = [];

    public double End { get; set; }

    /// <summary>Silences one tone between two times, as a frequency-selective fade would.</summary>
    public void Fade(int tone, double from, double to) => _fades.Add((tone, from, to));

    public void Add(double start, Dictionary<int, int[]> phases, double amplitude)
    {
        _bursts.Add((start, phases, amplitude));
        var length = phases.Values.Max(p => p.Length) / Pactor3Protocol.SymbolRate;
        End = Math.Max(End, start + length + 0.3);
    }

    /// <summary>Interleaved I/Q at <paramref name="rate"/>, the signal shifted by <paramref name="offsetHz"/>; total power per burst = amplitude².</summary>
    public float[] ToIq(double rate, double offsetHz = 0)
    {
        var iq = new float[2 * (int)Math.Ceiling(End * rate)];
        var perSymbol = rate / Pactor3Protocol.SymbolRate;
        foreach (var (start, phases, amplitude) in _bursts)
        {
            var a = amplitude / Math.Sqrt(phases.Count);
            var first = (int)Math.Round(start * rate);
            foreach (var (tone, p) in phases)
            {
                var w = 2 * Math.PI * (Pactor3Protocol.ToneOffsetHz(tone) + offsetHz) / rate;
                var samples = (int)Math.Round(p.Length * perSymbol);
                var fades = _fades.Where(f => f.Tone == tone).ToList();
                for (var i = 0; i < samples && first + i < iq.Length / 2; i++)
                {
                    var t = (first + i) / rate;
                    if (fades.Any(f => t >= f.From && t < f.To))
                    {
                        continue;
                    }

                    var phase = (w * (first + i)) + (Math.PI / 2 * p[Math.Min(p.Length - 1, (int)(i / perSymbol))]);
                    iq[2 * (first + i)] += (float)(a * Math.Cos(phase));
                    iq[(2 * (first + i)) + 1] += (float)(a * Math.Sin(phase));
                }
            }
        }

        return iq;
    }
}
