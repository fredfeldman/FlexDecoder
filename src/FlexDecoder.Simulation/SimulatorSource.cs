using System.Diagnostics;
using FlexDecoder.Dsp;
using FlexDecoder.Signal;

namespace FlexDecoder.Simulation;

/// <summary>One signal on the simulated band.</summary>
/// <param name="Type">A <see cref="SyntheticSignals"/> type.</param>
/// <param name="CentreHz">Where the signal's centre sits, absolute.</param>
/// <param name="SnrDb">Signal over the noise in 3 kHz (bursty signals: while on).</param>
/// <param name="Channel">An <see cref="HfChannelProfile"/> name: AWGN, Good, Moderate, Poor, Flutter, Flat.</param>
public sealed record SimulatedSignal(string Type, double CentreHz, double SnrDb, string Channel = "Moderate", bool Enabled = true);

/// <summary>What became of one signal when the band was rendered.</summary>
public sealed record RenderedSignal(SimulatedSignal Signal, bool Placed, string? Problem);

/// <summary>
/// A simulated receiver: complex I/Q like a DAX IQ stream, carrying synthetic signals (made by
/// the modes' own encoders where there are some), each through its own HF channel, over white
/// noise, paced in real time. The signals are rendered once for <see cref="LoopSeconds"/> and
/// repeat; the noise never does. Nothing is transmitted: it only feeds the app's own decoders.
/// </summary>
public sealed class SimulatorSource : SignalSourceBase
{
    /// <summary>Rendered length; the signals repeat after this.</summary>
    public const double LoopSeconds = 32;

    /// <summary>Noise power over the whole stream, dBFS.</summary>
    public const double NoiseDbfs = -50;

    private const int PairsPerBlock = 4096;

    private readonly double _centreHz;
    private readonly double _rate;
    private float[] _band = [];
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _seed;

    /// <param name="sampleRate">24, 48, 96 or 192 kHz, as DAX IQ.</param>
    /// <param name="seed">Fixes the signals' content and the noise (tests); different every time when null.</param>
    public SimulatorSource(double centreHz, double sampleRate, IEnumerable<SimulatedSignal> signals, int? seed = null)
    {
        _seed = seed ?? Environment.TickCount;
        if (sampleRate % SyntheticSignals.Rate != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "The rate must be a multiple of 24 kHz.");
        }

        _centreHz = centreHz;
        _rate = sampleRate;
        Signals = [.. signals];
    }

    public override string Name => FlexDecoder.Core.Decoding.SimulatedStream.Name;

    public override SampleKind Kind => SampleKind.Complex;

    public IReadOnlyList<SimulatedSignal> Signals { get; private set; }

    /// <summary>What happened to each signal in the latest render.</summary>
    public IReadOnlyList<RenderedSignal> Rendered { get; private set; } = [];

    /// <summary>Raised after a render (start or <see cref="UpdateAsync"/>).</summary>
    public event EventHandler? RenderCompleted;

    /// <summary>Replaces the signals; the stream goes on with the new band once it is rendered.</summary>
    public async Task UpdateAsync(IEnumerable<SimulatedSignal> signals, CancellationToken ct = default)
    {
        var list = signals.ToList();
        var (band, rendered) = await Task.Run(() => Render(list, _centreHz, _rate, Interlocked.Increment(ref _seed), ct), ct).ConfigureAwait(false);
        Signals = list;
        Rendered = rendered;
        Volatile.Write(ref _band, band);
        RenderCompleted?.Invoke(this, EventArgs.Empty);
    }

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (State is SignalSourceState.Running or SignalSourceState.Starting)
        {
            return;
        }

        SetState(SignalSourceState.Starting, "Rendering the signals…");
        SetTuning(_rate, _centreHz);
        try
        {
            await UpdateAsync(Signals, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetState(SignalSourceState.Faulted, $"Could not render the signals: {ex.Message}");
            return;
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => PlayAsync(_cts.Token));
        SetState(SignalSourceState.Running);
    }

    public override async Task StopAsync()
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is not null)
            {
                await _loop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
        _cts = null;
        _loop = null;
        if (State != SignalSourceState.Stopped)
        {
            SetState(SignalSourceState.Stopped);
        }
    }

    /// <summary>
    /// The band: every enabled signal through its channel, resampled to the stream rate, moved to
    /// its frequency and scaled to its SNR against <see cref="NoiseDbfs"/> (noise not included).
    /// </summary>
    public static (float[] Band, IReadOnlyList<RenderedSignal> Rendered) Render(IReadOnlyList<SimulatedSignal> signals, double centreHz, double rate,
        int seed, CancellationToken ct = default)
    {
        var pairs = (int)(LoopSeconds * rate);
        var band = new float[2 * pairs];
        var rendered = new List<RenderedSignal>();
        var noiseDensity = Math.Pow(10, NoiseDbfs / 10) / rate; // per Hz
        var up = (int)(rate / SyntheticSignals.Rate);
        var random = new Random(seed);
        foreach (var s in signals)
        {
            ct.ThrowIfCancellationRequested();
            if (!s.Enabled)
            {
                rendered.Add(new RenderedSignal(s, false, "off"));
                continue;
            }

            var offset = s.CentreHz - centreHz;
            if (Math.Abs(offset) > 0.45 * rate - 1500)
            {
                rendered.Add(new RenderedSignal(s, false, $"outside the stream ({centreHz / 1e3 - (rate / 2e3):0.#}–{centreHz / 1e3 + (rate / 2e3):0.#} kHz)"));
                continue;
            }

            HfChannelProfile profile;
            try
            {
                profile = HfChannelProfile.Parse(s.Channel);
            }
            catch (ArgumentException ex)
            {
                rendered.Add(new RenderedSignal(s, false, ex.Message));
                continue;
            }

            var signal = SyntheticSignals.Make(s.Type, LoopSeconds, new Random(random.Next()));
            var onPower = SyntheticSignals.OnPower(signal.Iq);
            // Faded, without noise (the stream's own noise is added as it plays).
            var faded = HfChannelSimulator.Apply(signal.Iq, SyntheticSignals.Rate, profile, onPower, 300, 0, 0, 0, new Random(random.Next()));
            var atRate = up == 1 ? faded : new RationalResampler(up, 1, SyntheticSignals.Rate, 11_000).Process(faded);
            var gain = Math.Sqrt(noiseDensity * 3000 * Math.Pow(10, s.SnrDb / 10) / onPower) * (up == 1 ? 1 : 1.0);
            var step = 2 * Math.PI * offset / rate;
            var phase = random.NextDouble() * 2 * Math.PI;
            var n = Math.Min(pairs, atRate.Length / 2);
            for (var i = 0; i < n; i++)
            {
                var (sin, cos) = Math.SinCos(phase);
                phase += step;
                if (phase > Math.PI)
                {
                    phase -= 2 * Math.PI;
                }

                double re = atRate[2 * i], im = atRate[(2 * i) + 1];
                band[2 * i] += (float)(gain * ((re * cos) - (im * sin)));
                band[(2 * i) + 1] += (float)(gain * ((re * sin) + (im * cos)));
            }

            rendered.Add(new RenderedSignal(s, true, null));
        }

        return (band, rendered);
    }

    private async Task PlayAsync(CancellationToken ct)
    {
        var random = new Random(Interlocked.Increment(ref _seed));
        var sigma = (float)Math.Sqrt(Math.Pow(10, NoiseDbfs / 10) / 2);
        var clock = Stopwatch.StartNew();
        long sent = 0;
        var at = 0;
        while (!ct.IsCancellationRequested)
        {
            var band = Volatile.Read(ref _band);
            var block = new float[2 * PairsPerBlock];
            for (var i = 0; i < PairsPerBlock; i++)
            {
                if (band.Length > 0)
                {
                    at %= band.Length / 2;
                    block[2 * i] = band[2 * at];
                    block[(2 * i) + 1] = band[(2 * at) + 1];
                    at++;
                }

                block[2 * i] += sigma * (float)Gauss(random);
                block[(2 * i) + 1] += sigma * (float)Gauss(random);
            }

            sent += PairsPerBlock;
            var due = TimeSpan.FromSeconds(sent / _rate) - clock.Elapsed;
            if (due > TimeSpan.Zero)
            {
                await Task.Delay(due, ct).ConfigureAwait(false);
            }

            Publish(block);
        }
    }

    private static double Gauss(Random random) => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
}
