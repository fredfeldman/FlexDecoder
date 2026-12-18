using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlexDecoder.Signal.Soapy;

/// <summary>What a SoapySDR stream opens and how it sets the device up.</summary>
/// <param name="Args">Device arguments ("driver=rtlsdr,serial=00000001").</param>
/// <param name="Label">Name to show for the device.</param>
/// <param name="SampleRate">Samples per second.</param>
/// <param name="CenterHz">Centre frequency.</param>
/// <param name="Antenna">Antenna input, or null for the driver's default.</param>
/// <param name="Settings">Driver settings applied after opening, "key=value,key=value" (e.g. "direct_samp=2" for HF on an RTL-SDR).</param>
/// <param name="AutomaticGain">The driver's automatic gain, where it has one.</param>
/// <param name="GainDb">Overall gain with automatic gain off, dB (clamped to the device's range).</param>
public sealed record SoapyOptions(string Args, string Label, int SampleRate, double CenterHz, string? Antenna = null, string? Settings = null,
    bool AutomaticGain = true, double GainDb = 30);

/// <summary>
/// I/Q from any radio SoapySDR has a module for (RTL-SDR, HackRF, LimeSDR, PlutoSDR, Airspy,
/// SDRplay …), over SoapySDR's C API. A thread reads the CF32 stream; the app owns the tuning.
/// </summary>
public sealed class SoapySdrSource : SignalSourceBase, ITunableSource
{
    /// <summary>Rates offered, samples per second: common to RTL-SDR, HackRF, Lime, Pluto …; checked against the device on start.</summary>
    public static IReadOnlyList<int> CommonSampleRates { get; } = [250_000, 1_024_000, 1_200_000, 2_000_000, 2_048_000, 2_400_000];

    public const int DefaultSampleRate = 1_024_000;
    public const double DefaultCenterFrequencyHz = 10_000_000;

    private const int ReadTimeoutUs = 100_000;
    private const int MaxConsecutiveErrors = 20;
    private static readonly TimeSpan SampleTimeout = TimeSpan.FromSeconds(5);

    private readonly ISoapyDriver _driver;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _bufferLock = new();
    private SoapyOptions _options;
    private ISoapyDevice? _device;
    private Thread? _reader;
    private volatile bool _stopReading;
    private float[] _buffer = [];
    private int _fill;

    public SoapySdrSource(SoapyOptions options, ISoapyDriver? driver = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Args);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.SampleRate);
        if (!IsTunable(options.CenterHz))
        {
            throw new ArgumentOutOfRangeException(nameof(options), RangeMessage(options.CenterHz));
        }

        _options = options;
        _driver = driver ?? SoapyNativeDriver.Instance;
        _logger = (ILogger?)loggerFactory?.CreateLogger<SoapySdrSource>() ?? NullLogger.Instance;
    }

    public SoapyOptions Options => _options;

    public override string Name => $"SoapySDR {_options.Label}";

    public override SampleKind Kind => SampleKind.Complex;

    /// <summary>Driver and hardware as SoapySDR names them, once started.</summary>
    public string? Hardware { get; private set; }

    /// <summary>The antenna in use, once started.</summary>
    public string? Antenna { get; private set; }

    /// <summary>Whether automatic gain is on (false where the driver has none).</summary>
    public bool AutomaticGainOn { get; private set; }

    /// <summary>The gain set with automatic gain off, dB, once started.</summary>
    public double GainDb { get; private set; }

    /// <summary>The device's tuning ranges, once started.</summary>
    public IReadOnlyList<SoapyRange> FrequencyRanges { get; private set; } = [];

    /// <summary>Anything from 1 kHz to 6 GHz is passed to the driver, which has the last word.</summary>
    private static bool IsTunable(double hz) => hz is >= 1e3 and <= 6e9;

    private static string RangeMessage(double hz) => $"{hz / 1e3:0.###} kHz is outside 1 kHz – 6 GHz.";

    public override async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Running or SignalSourceState.Starting)
            {
                return;
            }

            SetState(SignalSourceState.Starting, $"Opening {_options.Label}…");
            try
            {
                await Task.Run(OpenAndStart, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SoapyException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "SoapySDR {Args} did not start", _options.Args);
                CloseDevice();
                SetState(SignalSourceState.Faulted, ex is OperationCanceledException ? "Cancelled." : ex.Message);
                return;
            }

            SetState(SignalSourceState.Running, $"{Hardware}: streaming at {SampleRate / 1000:0.###} kHz.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OpenAndStart()
    {
        var o = _options;
        var device = _driver.Open(o.Args);
        _device = device;
        Hardware = string.IsNullOrEmpty(device.HardwareKey) ? device.DriverKey : $"{device.DriverKey} ({device.HardwareKey})";
        FrequencyRanges = device.FrequencyRanges;
        foreach (var (key, value) in SoapyArgs.Parse(o.Settings))
        {
            device.WriteSetting(key, value);
        }

        if (device.SampleRateRanges.Count > 0 && !device.SampleRateRanges.Any(r => r.Contains(o.SampleRate)))
        {
            throw new SoapyException(
                $"{Hardware} does not offer {o.SampleRate / 1e3:0.###} kHz. It offers {string.Join(", ", device.SampleRateRanges)}.");
        }

        device.SetSampleRate(o.SampleRate);
        device.SetFrequency(o.CenterHz);
        if (!string.IsNullOrWhiteSpace(o.Antenna))
        {
            var antenna = device.Antennas.FirstOrDefault(a => string.Equals(a, o.Antenna.Trim(), StringComparison.OrdinalIgnoreCase));
            if (device.Antennas.Count > 0 && antenna is null)
            {
                throw new SoapyException($"{Hardware} has no antenna \"{o.Antenna.Trim()}\". It has {string.Join(", ", device.Antennas)}.");
            }

            device.SetAntenna(antenna ?? o.Antenna.Trim());
        }

        Antenna = string.IsNullOrWhiteSpace(o.Antenna) ? device.Antennas.FirstOrDefault() : o.Antenna.Trim();
        ApplyGain(device, o.AutomaticGain, o.GainDb);
        if (device.FrequencyRanges.Count > 0 && !device.FrequencyRanges.Any(r => r.Contains(o.CenterHz)))
        {
            // Not refused: an RTL-SDR in direct sampling tunes HF while reporting only its tuner's range.
            _logger.LogWarning("{Hardware}: {Centre:0.000} kHz is outside the ranges it reports ({Ranges})", Hardware, o.CenterHz / 1e3, string.Join(", ", device.FrequencyRanges));
        }

        var mtu = device.StartStream();
        lock (_bufferLock)
        {
            // About 10 ms per block.
            _buffer = new float[2 * Math.Max(256, o.SampleRate / 100)];
            _fill = 0;
        }

        SetTuning(o.SampleRate, o.CenterHz);
        _stopReading = false;
        _reader = new Thread(() => ReadLoop(device, mtu)) { IsBackground = true, Name = $"SoapySDR {o.Label}" };
        _reader.Start();
        _logger.LogInformation("SoapySDR {Hardware} streaming: {Rate} S/s at {Centre:0.000000} MHz, MTU {Mtu}, antenna {Antenna}, gain {Gain}",
            Hardware, o.SampleRate, o.CenterHz / 1e6, mtu, Antenna, AutomaticGainOn ? "automatic" : $"{GainDb:0.#} dB");
    }

    private void ApplyGain(ISoapyDevice device, bool automatic, double gainDb)
    {
        if (automatic && device.HasAutomaticGain)
        {
            device.SetAutomaticGain(true);
            AutomaticGainOn = true;
            return;
        }

        if (device.HasAutomaticGain)
        {
            device.SetAutomaticGain(false);
        }

        var range = device.GainRange;
        GainDb = range.Maximum > range.Minimum ? Math.Clamp(gainDb, range.Minimum, range.Maximum) : gainDb;
        device.SetGain(GainDb);
        AutomaticGainOn = false;
    }

    private void ReadLoop(ISoapyDevice device, int mtu)
    {
        var iq = new float[2 * Math.Max(mtu, 1024)];
        var errors = 0;
        var lastSamples = Environment.TickCount64;
        while (!_stopReading)
        {
            int n;
            try
            {
                n = device.Read(iq, ReadTimeoutUs);
            }
            catch (Exception ex)
            {
                // Anything thrown on this thread would end the app: fault the stream instead.
                Fail($"Reading from {Hardware} failed: {ex.Message}");
                return;
            }

            if (n > 0)
            {
                errors = 0;
                lastSamples = Environment.TickCount64;
                Gather(iq.AsSpan(0, 2 * Math.Min(n, iq.Length / 2)));
                continue;
            }

            if (n == SoapyErrors.Overflow)
            {
                // Samples were lost (the reader was late); the stream goes on.
                CountLostPackets(1);
                continue;
            }

            if (n != SoapyErrors.Timeout && n != 0 && ++errors >= MaxConsecutiveErrors)
            {
                Fail($"{Hardware} stopped streaming ({SoapyErrors.Name(n)}): unplugged?");
                return;
            }

            if (Environment.TickCount64 - lastSamples > SampleTimeout.TotalMilliseconds)
            {
                Fail($"No samples from {Hardware} for 5 seconds (unplugged?).");
                return;
            }
        }
    }

    internal void Gather(ReadOnlySpan<float> iq)
    {
        lock (_bufferLock)
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            while (!iq.IsEmpty)
            {
                var n = Math.Min(iq.Length, _buffer.Length - _fill);
                iq[..n].CopyTo(_buffer.AsSpan(_fill));
                _fill += n;
                iq = iq[n..];
                if (_fill == _buffer.Length)
                {
                    Publish(_buffer);
                    _buffer = new float[_buffer.Length];
                    _fill = 0;
                }
            }
        }
    }

    /// <summary>From the read thread: stopping joins that thread, so it happens on another.</summary>
    private void Fail(string why) => _ = Task.Run(() => FaultAsync(why));

    private async Task FaultAsync(string why)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State != SignalSourceState.Running)
            {
                return;
            }

            _logger.LogWarning("SoapySDR {Hardware}: {Why}", Hardware, why);
            CloseDevice();
            SetState(SignalSourceState.Faulted, why);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> RetuneAsync(double centerHz, CancellationToken ct = default)
    {
        if (!IsTunable(centerHz))
        {
            return RangeMessage(centerHz);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_device is not { } device || State != SignalSourceState.Running)
            {
                return "The stream is not running.";
            }

            try
            {
                device.SetFrequency(centerHz);
            }
            catch (SoapyException ex)
            {
                return ex.Message;
            }

            _logger.LogInformation("SoapySDR retuned: {Old:0.000000} → {New:0.000000} MHz", _options.CenterHz / 1e6, centerHz / 1e6);
            _options = _options with { CenterHz = centerHz };
            lock (_bufferLock)
            {
                // A part-filled block holds samples from the old frequency: drop it.
                _fill = 0;
                SetTuning(SampleRate, centerHz);
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Changes the gain; applied at once when running, else at the next start. Returns null on success.</summary>
    public async Task<string?> SetGainAsync(bool automatic, double gainDb, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _options = _options with { AutomaticGain = automatic, GainDb = gainDb };
            if (_device is not { } device || State != SignalSourceState.Running)
            {
                return null;
            }

            try
            {
                ApplyGain(device, automatic, gainDb);
                return null;
            }
            catch (SoapyException ex)
            {
                return ex.Message;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public override async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State is SignalSourceState.Stopped or SignalSourceState.Faulted)
            {
                CloseDevice();
                return;
            }

            SetState(SignalSourceState.Stopping);
            await Task.Run(CloseDevice).ConfigureAwait(false);
            SetState(SignalSourceState.Stopped);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the read thread first: the stream must not be closed under a read.</summary>
    private void CloseDevice()
    {
        _stopReading = true;
        if (_reader is { } reader && reader != Thread.CurrentThread)
        {
            reader.Join(TimeSpan.FromSeconds(2));
        }

        _reader = null;
        var device = Interlocked.Exchange(ref _device, null);
        if (device is not null)
        {
            try
            {
                device.StopStream();
            }
            catch (SoapyException ex)
            {
                _logger.LogDebug(ex, "SoapySDR stop");
            }

            device.Dispose();
        }

        lock (_bufferLock)
        {
            _buffer = [];
            _fill = 0;
        }
    }
}
