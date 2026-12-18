namespace FlexDecoder.Dsp;

/// <summary>A trace of a spectrum analyser.</summary>
public enum TraceKind
{
    /// <summary>The latest frame.</summary>
    Live,

    /// <summary>Running mean of the power in each bin.</summary>
    Average,

    /// <summary>Highest level seen in each bin.</summary>
    MaxHold,

    /// <summary>Lowest level seen in each bin.</summary>
    MinHold,
}

/// <summary>
/// The traces of a spectrum analyser, built from successive frames: the latest frame, a running
/// average of the power, and the highest and lowest level seen in each bin. Starts again when the
/// span or the number of bins changes. Each trace is a new frame, so one handed out stays as it was.
/// </summary>
public sealed class SpectrumTraces
{
    private double[] _averagePower = [];
    private int _averaged;
    private int _averageCount = 10;

    /// <summary>
    /// Frames in the average. The first frames are averaged evenly, then each new one has a
    /// weight of 1 / <see cref="AverageCount"/>.
    /// </summary>
    public int AverageCount
    {
        get => _averageCount;
        set => _averageCount = Math.Max(1, value);
    }

    /// <summary>Frames added since the traces last started.</summary>
    public long Frames { get; private set; }

    public SpectrumFrame? Live { get; private set; }

    public SpectrumFrame? Average { get; private set; }

    public SpectrumFrame? MaxHold { get; private set; }

    public SpectrumFrame? MinHold { get; private set; }

    public SpectrumFrame? this[TraceKind kind] => kind switch
    {
        TraceKind.Average => Average,
        TraceKind.MaxHold => MaxHold,
        TraceKind.MinHold => MinHold,
        _ => Live,
    };

    public void Add(SpectrumFrame frame)
    {
        if (Live is not { } last || last.PowerDb.Length != frame.PowerDb.Length || last.LowHz != frame.LowHz || last.HighHz != frame.HighHz)
        {
            Clear();
        }

        var n = frame.PowerDb.Length;
        if (_averagePower.Length != n)
        {
            _averagePower = new double[n];
        }

        var weight = 1.0 / Math.Min(++_averaged, AverageCount);
        var average = new float[n];
        var max = new float[n];
        var min = new float[n];
        var oldMax = MaxHold?.PowerDb;
        var oldMin = MinHold?.PowerDb;
        for (var i = 0; i < n; i++)
        {
            var db = frame.PowerDb[i];
            var power = Math.Pow(10, db / 10.0);
            _averagePower[i] += weight * (power - _averagePower[i]);
            average[i] = (float)(10 * Math.Log10(Math.Max(_averagePower[i], 1e-20)));
            max[i] = oldMax is null ? db : Math.Max(oldMax[i], db);
            min[i] = oldMin is null ? db : Math.Min(oldMin[i], db);
        }

        Live = frame;
        Average = frame with { PowerDb = average };
        MaxHold = frame with { PowerDb = max };
        MinHold = frame with { PowerDb = min };
        Frames++;
    }

    /// <summary>Forgets every trace; the next frame starts them again.</summary>
    public void Clear()
    {
        Live = Average = MaxHold = MinHold = null;
        _averagePower = [];
        _averaged = 0;
        Frames = 0;
    }
}
