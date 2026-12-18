using System.Diagnostics;

namespace FlexDecoder.Signal.Recording;

/// <summary>Plays back an I/Q recording: SigMF (FlexDecoder's own, or another program's) or an older <c>.cf32</c> with its sidecar.</summary>
/// <param name="samplesPath">Either file of a SigMF recording, or a <c>.cf32</c> file with its <c>.json</c> sidecar beside it.</param>
/// <param name="realTime">Pace playback at the recorded rate (true) or read as fast as possible (false, for tests and batch decoding).</param>
public sealed class IqFileSource(string samplesPath, bool realTime = true) : SignalSourceBase
{
    private const int PairsPerBlock = 4096;

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private IqRecording? _meta;

    public override string Name => $"File {Path.GetFileName(SigMfMeta.IsSigMf(samplesPath) ? SigMfMeta.BasePath(samplesPath) : samplesPath)}";

    public override SampleKind Kind => SampleKind.Complex;

    public override Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (State is SignalSourceState.Running or SignalSourceState.Starting)
        {
            return Task.CompletedTask;
        }

        SetState(SignalSourceState.Starting);
        try
        {
            _meta = IqRecording.Load(samplesPath);
            SetTuning(_meta.SampleRate, _meta.CenterFrequencyHz);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or FormatException)
        {
            SetState(SignalSourceState.Faulted, $"Cannot read recording: {ex.Message}");
            return Task.CompletedTask;
        }

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => PlayAsync(_cts.Token));
        SetState(SignalSourceState.Running);
        return Task.CompletedTask;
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

    private async Task PlayAsync(CancellationToken ct)
    {
        try
        {
            var meta = _meta!;
            var size = IqSampleFormat.BytesPerSample(meta.SampleFormat)
                ?? throw new InvalidDataException($"I/Q format {meta.SampleFormat} cannot be played.");
            await using var file = IqRecording.OpenSamples(IqRecording.SamplesPath(samplesPath), 1 << 20, useAsync: true);
            var bytes = new byte[PairsPerBlock * size];
            var clock = Stopwatch.StartNew();
            long pairsSent = 0;

            while (!ct.IsCancellationRequested)
            {
                var read = await file.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                var usable = read - (read % size);
                if (meta.SampleCount is { } limit)
                {
                    usable = (int)Math.Min(usable, Math.Max(0, limit - pairsSent) * size);
                }

                if (usable == 0)
                {
                    break;
                }

                var samples = IqSampleFormat.ToFloat(bytes.AsSpan(0, usable), meta.SampleFormat);
                pairsSent += usable / size;

                if (realTime)
                {
                    // Hand the block over when its last sample would have arrived live, as a radio
                    // does: blocks are stamped on arrival, and consumers time samples from that.
                    var due = TimeSpan.FromSeconds(pairsSent / SampleRate) - clock.Elapsed;
                    if (due > TimeSpan.Zero)
                    {
                        await Task.Delay(due, ct).ConfigureAwait(false);
                    }
                }

                Publish(samples);

                if (read < bytes.Length)
                {
                    break;
                }
            }

            SetState(SignalSourceState.Stopped, "End of recording.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetState(SignalSourceState.Faulted, ex.Message);
        }
    }
}
