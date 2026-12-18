using System.Runtime.InteropServices;

namespace FlexDecoder.Signal.Recording;

/// <summary>
/// Writes complex sample blocks as raw cf32: a SigMF recording when the path ends in
/// <c>.sigmf-data</c> (its <c>.sigmf-meta</c> beside it), else a <c>.cf32</c> file plus a
/// <c>.json</c> sidecar. The description is written from the first block, so it records the rate and frequency in use.
/// If either changes mid-recording the recording is stopped (a file holds one tuning only).
/// </summary>
public sealed class IqRecorder : IDisposable
{
    private readonly string _source;
    private FileStream? _file;
    private IqRecording? _meta;
    private const long FlushIntervalMs = 1000;
    private long _lastFlushMs = Environment.TickCount64;

    public IqRecorder(string samplesPath, string source)
    {
        Path = samplesPath;
        _source = source;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(samplesPath))!);
        _file = new FileStream(samplesPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 20);
    }

    public string Path { get; }

    public long SamplesWritten { get; private set; }

    public long BytesWritten => SamplesWritten * 8;

    public bool IsOpen => _file is not null;

    /// <summary>Why the recorder stopped by itself, if it did.</summary>
    public string? StopReason { get; private set; }

    /// <summary>Appends a block. Returns false once the recorder has closed.</summary>
    public bool Write(SampleBlock block)
    {
        if (_file is null)
        {
            return false;
        }

        if (block.Kind != SampleKind.Complex)
        {
            throw new ArgumentException("Only complex (I/Q) blocks can be recorded.", nameof(block));
        }

        if (_meta is null)
        {
            if (block.SampleRate <= 0)
            {
                return true; // wait until the rate is known
            }

            _meta = new IqRecording(block.SampleRate, block.CenterFrequencyHz, DateTimeOffset.UtcNow, _source);
            try
            {
                _meta.Save(Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(ex);
            }
        }
        else if (block.SampleRate != _meta.SampleRate || block.CenterFrequencyHz != _meta.CenterFrequencyHz)
        {
            StopReason = "The sample rate or frequency changed, so the recording was stopped.";
            Dispose();
            return false;
        }

        // .NET on Windows/x64/ARM64 is little-endian, matching cf32le.
        try
        {
            _file.Write(MemoryMarshal.AsBytes(block.Samples.AsSpan()));

            // Hand the buffer to the OS about once a second, so a reader of the growing file
            // (FdScan, playback) is no more than a second behind at any sample rate.
            var now = Environment.TickCount64;
            if (now - _lastFlushMs >= FlushIntervalMs)
            {
                _file.Flush();
                _lastFlushMs = now;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(ex); // disk full, drive removed…
        }

        SamplesWritten += block.SampleCount;
        return true;
    }

    /// <summary>Stops the recording after a write error, keeping what was written.</summary>
    private bool Fail(Exception ex)
    {
        StopReason = $"The recording could not be written, so it was stopped: {ex.Message}";
        Dispose();
        return false;
    }

    public void Dispose()
    {
        try
        {
            _file?.Dispose(); // flushes the buffer, which fails on a full or missing disk
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StopReason ??= $"The end of the recording could not be written: {ex.Message}";
        }

        _file = null;

        // Nothing usable was recorded: remove the empty file.
        if (_meta is null && File.Exists(Path) && new FileInfo(Path).Length == 0)
        {
            File.Delete(Path);
        }
    }
}
