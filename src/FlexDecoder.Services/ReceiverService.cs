using System.IO;
using FlexDecoder.Engine;
using FlexDecoder.Signal;
using FlexDecoder.Signal.Airspy;
using FlexDecoder.Signal.Bladerf;
using FlexDecoder.Signal.Flex;
using FlexDecoder.Signal.Hackrf;
using FlexDecoder.Signal.Kiwi;
using FlexDecoder.Signal.OpenHpsdr;
using FlexDecoder.Signal.Recording;
using FlexDecoder.Signal.RtlSdr;
using FlexDecoder.Signal.Sdrplay;
using FlexDecoder.Signal.Soapy;
using FlexDecoder.Signal.SoundCard;
using FlexDecoder.Signal.SpyServer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlexDecoder.Services;

/// <summary>
/// Owns the running signal sources (any number: several DAX IQ panadapters, DAX audio, file
/// playback), FlexRadio discovery, and for each stream its fan-out, its attachment to the
/// decoder engine and an optional I/Q recorder.
/// </summary>
public sealed class ReceiverService(DecoderEngine engine, ILoggerFactory loggerFactory, ILogger<ReceiverService> logger) : IHostedService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly List<ReceiverStream> _streams = [];
    private int _nextId = 1;

    public FlexDiscoveryListener Discovery { get; } = new(loggerFactory.CreateLogger<FlexDiscoveryListener>());

    public string DefaultRecordingFolder { get; } = Path.Combine(AppPaths.Root, "recordings");

    /// <summary>Streams in the order they were started.</summary>
    public IReadOnlyList<ReceiverStream> Streams
    {
        get
        {
            lock (_lock)
            {
                return [.. _streams];
            }
        }
    }

    /// <summary>Raised (on any thread) when a stream starts, stops, changes state or starts/stops recording.</summary>
    public event EventHandler? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Discovery.Start();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var stream in Streams)
        {
            await StopStreamAsync(stream).ConfigureAwait(false);
        }

        await Discovery.StopAsync().ConfigureAwait(false);
    }

    public Task<ReceiverStream> StartFlexDaxIqAsync(string host, int daxIqChannel, int daxIqRate, CancellationToken ct = default) =>
        StartStreamAsync(() => new FlexDaxIqSource(host, FlexRadioInfo.DefaultApiPort, daxIqChannel, loggerFactory, daxIqRate), ct);

    public Task<ReceiverStream> StartFlexDaxAudioAsync(string host, int daxChannel, CancellationToken ct = default) =>
        StartStreamAsync(() => new FlexDaxAudioSource(host, FlexRadioInfo.DefaultApiPort, daxChannel, loggerFactory), ct);

    /// <summary>
    /// Starts an Airspy HF+ over USB. With no serial number, the first receiver found is used.
    /// </summary>
    public async Task<ReceiverStream> StartAirspyHfAsync(ulong? serial, int sampleRate, double centerHz, AirspyHfGain gain, CancellationToken ct = default)
    {
        var chosen = serial ?? await Task.Run(() => ListAirspyHf().FirstOrDefault(), ct).ConfigureAwait(false);
        if (chosen == 0)
        {
            throw new InvalidOperationException("No Airspy HF+ is plugged in.");
        }

        return await StartStreamAsync(() => new AirspyHfSource(chosen, sampleRate, centerHz, gain, AirspyHfNativeDriver.Instance, loggerFactory), ct).ConfigureAwait(false);
    }

    /// <summary>Serial numbers of the Airspy HF+ receivers plugged in. Throws <see cref="InvalidOperationException"/> when the library is missing.</summary>
    public IReadOnlyList<ulong> ListAirspyHf()
    {
        try
        {
            return AirspyHfNativeDriver.Instance.ListDevices();
        }
        catch (AirspyHfException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Starts an SDRplay RSP through SDRplay's API. With no serial number, the first RSP found is used.
    /// </summary>
    public async Task<ReceiverStream> StartSdrplayAsync(string? serial, int sampleRate, double centerHz, SdrplayGain gain, SdrplayAntenna antenna, CancellationToken ct = default)
    {
        var chosen = serial ?? (await Task.Run(ListSdrplay, ct).ConfigureAwait(false)).FirstOrDefault()?.Serial;
        if (string.IsNullOrEmpty(chosen))
        {
            throw new InvalidOperationException("No SDRplay RSP is free: none is plugged in, or another program has it open.");
        }

        return await StartStreamAsync(() => new SdrplaySource(chosen, sampleRate, centerHz, gain, antenna, SdrplayNativeDriver.Instance, loggerFactory), ct).ConfigureAwait(false);
    }

    /// <summary>The RSPs plugged in and free. Throws <see cref="InvalidOperationException"/> when the SDRplay API is missing or its service is not running.</summary>
    public IReadOnlyList<SdrplayDeviceInfo> ListSdrplay()
    {
        try
        {
            return SdrplayNativeDriver.Instance.ListDevices();
        }
        catch (SdrplayException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Starts an RTL-SDR over USB.</summary>
    public async Task<ReceiverStream> StartRtlSdrAsync(RtlSdrOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(options.Serial) && (await Task.Run(ListRtlSdr, ct).ConfigureAwait(false)).Count == 0)
        {
            throw new InvalidOperationException("No RTL-SDR is plugged in (or it lacks the WinUSB driver: install it with Zadig).");
        }

        return await StartStreamAsync(() => new RtlSdrSource(options, RtlSdrNativeDriver.Instance, loggerFactory), ct).ConfigureAwait(false);
    }

    /// <summary>The RTL-SDRs plugged in. Throws <see cref="InvalidOperationException"/> when librtlsdr is missing.</summary>
    public IReadOnlyList<RtlSdrDeviceInfo> ListRtlSdr()
    {
        try
        {
            return RtlSdrNativeDriver.Instance.ListDevices();
        }
        catch (RtlSdrException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Starts a HackRF One or HackRF Pro over USB. With no serial number, the first one found is used.
    /// <paramref name="model"/> is the model the device list gave, or null when it could not say; the receiver's own board decides once open.
    /// </summary>
    public async Task<ReceiverStream> StartHackrfAsync(string? serial, int sampleRate, double centerHz, HackrfGain gain, HackrfModel? model = null, CancellationToken ct = default)
    {
        if (serial is null)
        {
            var first = (await Task.Run(ListHackrf, ct).ConfigureAwait(false)).FirstOrDefault();
            serial = first?.Serial;
            model = first?.Model;
        }

        if (string.IsNullOrEmpty(serial))
        {
            throw new InvalidOperationException("No HackRF is plugged in.");
        }

        return await StartStreamAsync(() => new HackrfSource(serial, sampleRate, centerHz, gain, HackrfNativeDriver.Instance, loggerFactory, model), ct).ConfigureAwait(false);
    }

    /// <summary>The HackRFs plugged in. Throws <see cref="InvalidOperationException"/> when libhackrf is missing.</summary>
    public IReadOnlyList<HackrfDeviceInfo> ListHackrf()
    {
        try
        {
            return HackrfNativeDriver.Instance.ListDevices();
        }
        catch (HackrfException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Starts a bladeRF over USB. With no serial number, the first one found is used.</summary>
    public async Task<ReceiverStream> StartBladerfAsync(string? serial, int sampleRate, double centerHz, BladerfGain gain, bool xb200, CancellationToken ct = default)
    {
        var chosen = serial ?? (await Task.Run(ListBladerf, ct).ConfigureAwait(false)).FirstOrDefault()?.Serial;
        if (string.IsNullOrEmpty(chosen))
        {
            throw new InvalidOperationException("No bladeRF is plugged in.");
        }

        var options = new BladerfOptions(chosen, sampleRate, centerHz, gain, xb200);
        return await StartStreamAsync(() => new BladerfSource(options, BladerfNativeDriver.Instance, loggerFactory), ct).ConfigureAwait(false);
    }

    /// <summary>The bladeRFs plugged in. Throws <see cref="InvalidOperationException"/> when libbladeRF is missing.</summary>
    public IReadOnlyList<BladerfDeviceInfo> ListBladerf()
    {
        try
        {
            return BladerfNativeDriver.Instance.ListDevices();
        }
        catch (BladerfException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Looks for OpenHPSDR radios on every network this PC is on, for about a second.</summary>
    public Task<IReadOnlyList<OpenHpsdrRadioInfo>> DiscoverOpenHpsdrAsync(CancellationToken ct = default) =>
        OpenHpsdrDiscovery.DiscoverAsync(TimeSpan.FromSeconds(1), ct);

    /// <summary>
    /// Connects to the OpenHPSDR radio at <paramref name="address"/> and starts one stream per
    /// frequency, each a receiver of the radio, all at <paramref name="sampleRate"/>.
    /// </summary>
    public async Task<IReadOnlyList<ReceiverStream>> StartOpenHpsdrAsync(string address, int sampleRate, IReadOnlyList<double> frequencies, OpenHpsdrGain gain, CancellationToken ct = default)
    {
        if (!System.Net.IPAddress.TryParse(address.Trim(), out var ip))
        {
            throw new InvalidOperationException($"\"{address.Trim()}\" is not an IP address. Look for radios, or type the radio's address (e.g. 192.168.1.30).");
        }

        var radio = await OpenHpsdrDiscovery.QueryAsync(new System.Net.IPEndPoint(ip, OpenHpsdrProtocol.Port), TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No OpenHPSDR radio answered at {ip}. Is it on, on this network, and running OpenHPSDR (Protocol 1 or 2) firmware?");
        if (radio.Busy)
        {
            throw new InvalidOperationException($"The {radio.BoardName} at {ip} is already streaming to a program (this one or another). Stop that first.");
        }

        var session = new OpenHpsdrSession(radio, sampleRate, frequencies, gain, loggerFactory);
        var streams = new List<ReceiverStream>();
        foreach (var source in session.Sources)
        {
            streams.Add(await StartStreamAsync(() => source, ct).ConfigureAwait(false));
            if (source.State == SignalSourceState.Faulted)
            {
                break;
            }
        }

        return streams;
    }

    /// <summary>Connects to a KiwiSDR over the network and streams one channel of I/Q.</summary>
    public Task<ReceiverStream> StartKiwiSdrAsync(string host, int port, double centerHz, string? password, bool agc, int manualGainDb, CancellationToken ct = default) =>
        StartStreamAsync(() => new KiwiSdrSource(host, port, centerHz, password, agc, manualGainDb, loggerFactory: loggerFactory), ct);

    /// <summary>Connects to a SpyServer over the network and streams its I/Q.</summary>
    public Task<ReceiverStream> StartSpyServerAsync(SpyServerOptions options, CancellationToken ct = default) =>
        StartStreamAsync(() => new SpyServerSource(options, loggerFactory), ct);

    /// <summary>Records from a sound card: a receiver's audio or a sound-card SDR's I/Q.</summary>
    public Task<ReceiverStream> StartSoundCardAsync(SoundCardOptions options, CancellationToken ct = default) =>
        StartStreamAsync(() => new SoundCardSource(options, WasapiSoundCardDriver.Instance, loggerFactory), ct);

    /// <summary>Windows' active recording devices. Throws <see cref="InvalidOperationException"/> when Windows cannot list them.</summary>
    public IReadOnlyList<SoundCardDeviceInfo> ListSoundCards()
    {
        try
        {
            return WasapiSoundCardDriver.Instance.ListDevices();
        }
        catch (SoundCardException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Opens a radio through SoapySDR and streams its I/Q.</summary>
    public Task<ReceiverStream> StartSoapyAsync(SoapyOptions options, CancellationToken ct = default) =>
        StartStreamAsync(() => new SoapySdrSource(options, SoapyNativeDriver.Instance, loggerFactory), ct);

    /// <summary>Devices SoapySDR's installed modules find. Throws <see cref="InvalidOperationException"/> when SoapySDR is missing.</summary>
    public IReadOnlyList<SoapyDeviceInfo> ListSoapy()
    {
        try
        {
            return SoapyNativeDriver.Instance.Enumerate();
        }
        catch (SoapyException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    /// <summary>Runs the Signal Simulator as a stream: synthetic signals over noise, in real time.</summary>
    public Task<ReceiverStream> StartSimulatorAsync(Simulation.SimulatorSource source, CancellationToken ct = default) =>
        StartStreamAsync(() => source, ct);

    /// <summary>Plays an I/Q recording (SigMF, or an older <c>.cf32</c>) in real time, as if it were a receiver.</summary>
    public Task<ReceiverStream> StartPlaybackAsync(string path, CancellationToken ct = default) =>
        StartStreamAsync(() => new IqFileSource(path, realTime: true), ct);

    private async Task<ReceiverStream> StartStreamAsync(Func<ISignalSource> create, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var source = create();
            if (Streams.Any(s => s.Name == source.Name && s.Source.State is not (SignalSourceState.Stopped or SignalSourceState.Faulted)))
            {
                await source.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException($"{source.Name} is already running.");
            }

            // A stopped or faulted stream of the same name is replaced.
            foreach (var old in Streams.Where(s => s.Name == source.Name))
            {
                await StopStreamCoreAsync(old).ConfigureAwait(false);
            }

            ReceiverStream stream;
            lock (_lock)
            {
                stream = new ReceiverStream(_nextId++, source);
                _streams.Add(stream);
            }

            source.StateChanged += OnSourceStateChanged;
            Changed?.Invoke(this, EventArgs.Empty);

            await source.StartAsync(ct).ConfigureAwait(false);
            if (source.State == SignalSourceState.Running)
            {
                // The source's channel is replaced on start, so the pump must begin afterwards.
                stream.DecoderAttachment = engine.Attach(source, stream.FanOut);
                stream.PumpCts = new CancellationTokenSource();
                stream.Pump = Task.Run(() => stream.FanOut.RunAsync(source, stream.PumpCts.Token));
            }

            return stream;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops a stream and removes it from the list.</summary>
    public async Task StopStreamAsync(ReceiverStream stream)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopStreamCoreAsync(stream).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopStreamCoreAsync(ReceiverStream stream)
    {
        StopRecording(stream);
        stream.Source.StateChanged -= OnSourceStateChanged;
        await stream.Source.StopAsync().ConfigureAwait(false);
        if (stream.DecoderAttachment is not null)
        {
            await stream.DecoderAttachment.DisposeAsync().ConfigureAwait(false);
            stream.DecoderAttachment = null;
        }

        if (stream.PumpCts is not null)
        {
            await stream.PumpCts.CancelAsync().ConfigureAwait(false);
            if (stream.Pump is not null)
            {
                await stream.Pump.ConfigureAwait(false);
            }

            stream.PumpCts.Dispose();
            stream.PumpCts = null;
            stream.Pump = null;
        }

        await stream.Source.DisposeAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _streams.Remove(stream);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Moves a stream to a new centre (FlexRadio DAX IQ: the pan's centre; DAX audio: the slice's
    /// dial; Airspy, SDRplay, HackRF, bladeRF …: the receiver's centre). Returns null on success, else why not.
    /// </summary>
    public Task<string?> RetuneAsync(ReceiverStream stream, double frequencyHz, CancellationToken ct = default) => stream.Source switch
    {
        ITunableSource tunable => tunable.RetuneAsync(frequencyHz, ct),
        _ => Task.FromResult<string?>("This stream cannot be retuned from here."),
    };

    /// <summary>Starts recording a stream to a new timestamped SigMF recording (I/Q streams only).</summary>
    public string StartRecording(ReceiverStream stream, string? folder)
    {
        var source = stream.Source;
        if (source.Kind != SampleKind.Complex)
        {
            throw new InvalidOperationException("Only I/Q streams can be recorded.");
        }

        folder = string.IsNullOrWhiteSpace(folder) ? DefaultRecordingFolder : folder;
        Directory.CreateDirectory(folder);
        var prefix = source switch
        {
            AirspyHfSource => "airspyhf",
            SdrplaySource => "sdrplay",
            KiwiSdrSource => "kiwisdr",
            SpyServerSource => "spyserver",
            SoapySdrSource => "soapysdr",
            RtlSdrSource => "rtlsdr",
            HackrfSource => "hackrf",
            BladerfSource => "bladerf",
            OpenHpsdrSource => "openhpsdr",
            SoundCardSource => "soundcard",
            _ => "flex",
        };
        var name = $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z";
        if (source.CenterFrequencyHz > 0)
        {
            name += $"-{source.CenterFrequencyHz / 1000:0}kHz";
        }

        var path = Path.Combine(folder, name + SigMfMeta.DataExtension);
        var recorder = new IqRecorder(path, source.Name);
        lock (stream.RecorderLock)
        {
            StopRecordingCore(stream);
            stream.RecorderField = recorder;
            stream.RecorderSubscription = stream.FanOut.Subscribe(block =>
            {
                lock (stream.RecorderLock)
                {
                    if (stream.RecorderField is { IsOpen: true } r && !r.Write(block))
                    {
                        logger.LogInformation("Recording stopped: {Reason}", r.StopReason);
                        ThreadPool.QueueUserWorkItem(_ => Changed?.Invoke(this, EventArgs.Empty));
                    }
                }
            });
        }

        logger.LogInformation("Recording {Source} to {Path}", source.Name, path);
        Changed?.Invoke(this, EventArgs.Empty);
        return path;
    }

    public void StopRecording(ReceiverStream stream)
    {
        lock (stream.RecorderLock)
        {
            StopRecordingCore(stream);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void StopRecordingCore(ReceiverStream stream)
    {
        stream.RecorderSubscription?.Dispose();
        stream.RecorderSubscription = null;
        if (stream.RecorderField is { } recorder)
        {
            logger.LogInformation("Recording closed: {Path}, {Samples} samples", recorder.Path, recorder.SamplesWritten);
            recorder.Dispose();
            stream.RecorderField = null;
        }
    }

    private void OnSourceStateChanged(object? sender, EventArgs e)
    {
        if (sender is ISignalSource { State: SignalSourceState.Faulted } source)
        {
            logger.LogWarning("Source {Source} faulted: {Message}", source.Name, source.StatusMessage);
            if (Streams.FirstOrDefault(s => s.Source == source) is { } stream)
            {
                lock (stream.RecorderLock)
                {
                    StopRecordingCore(stream);
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
