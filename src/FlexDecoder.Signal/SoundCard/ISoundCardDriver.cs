namespace FlexDecoder.Signal.SoundCard;

/// <summary>A sound card failed to list, open or capture.</summary>
public sealed class SoundCardException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A capture endpoint (line in, microphone, a radio's USB audio codec …).</summary>
public sealed record SoundCardDeviceInfo(string Id, string Name);

/// <summary>The format a capture delivers: interleaved frames of <paramref name="Channels"/> samples.</summary>
public sealed record SoundCardFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat)
{
    public int BytesPerFrame => Channels * BitsPerSample / 8;

    public override string ToString() => $"{SampleRate / 1e3:0.###} kHz, {Channels} ch, {BitsPerSample}-bit {(IsFloat ? "float" : "PCM")}";
}

/// <summary>How the channels of a capture become samples.</summary>
public enum SoundCardMode
{
    /// <summary>Audio from the left channel (or the only one).</summary>
    Left,

    /// <summary>Audio from the right channel.</summary>
    Right,

    /// <summary>Audio, both channels averaged.</summary>
    Mix,

    /// <summary>I/Q: left is I, right is Q (SoftRock and other sound-card SDRs).</summary>
    IQ,

    /// <summary>I/Q with the channels swapped: left is Q, right is I (the spectrum is mirrored otherwise).</summary>
    IQSwapped,
}

/// <summary>Lists and opens capture endpoints: Windows' WASAPI in the app, a fake in tests.</summary>
public interface ISoundCardDriver
{
    IReadOnlyList<SoundCardDeviceInfo> ListDevices();

    /// <summary>Opens <paramref name="id"/> (null: the default capture device).</summary>
    ISoundCardCapture Open(string? id);
}

/// <summary>An opened capture endpoint.</summary>
public interface ISoundCardCapture : IDisposable
{
    string Name { get; }

    SoundCardFormat Format { get; }

    /// <summary>Raw frames as they arrive, on the capture's own thread.</summary>
    event Action<ReadOnlyMemory<byte>>? DataAvailable;

    /// <summary>Capture ended: null when stopped, else why (device unplugged …).</summary>
    event Action<Exception?>? Stopped;

    void Start();

    void Stop();
}

/// <summary>Turns raw frames into the floats a source publishes.</summary>
public static class SoundCardSamples
{
    /// <summary>Samples written per frame: 1 for audio, 2 for I/Q.</summary>
    public static int PerFrame(SoundCardMode mode) => mode is SoundCardMode.IQ or SoundCardMode.IQSwapped ? 2 : 1;

    /// <summary>
    /// Converts whole frames of <paramref name="bytes"/> into <paramref name="output"/> (±1.0):
    /// one value per frame for audio, an I/Q pair for I/Q. Returns the number of floats written.
    /// </summary>
    public static int Convert(ReadOnlySpan<byte> bytes, SoundCardFormat format, SoundCardMode mode, Span<float> output)
    {
        var frameBytes = format.BytesPerFrame;
        if (frameBytes <= 0)
        {
            return 0;
        }

        var frames = Math.Min(bytes.Length / frameBytes, output.Length / PerFrame(mode));
        var stereo = format.Channels >= 2;
        var written = 0;
        for (var f = 0; f < frames; f++)
        {
            var frame = bytes.Slice(f * frameBytes, frameBytes);
            var left = Read(frame, 0, format);
            var right = stereo ? Read(frame, 1, format) : left;
            switch (mode)
            {
                case SoundCardMode.Left:
                    output[written++] = left;
                    break;
                case SoundCardMode.Right:
                    output[written++] = right;
                    break;
                case SoundCardMode.Mix:
                    output[written++] = (left + right) * 0.5f;
                    break;
                case SoundCardMode.IQ:
                    output[written++] = left;
                    output[written++] = right;
                    break;
                default:
                    output[written++] = right;
                    output[written++] = left;
                    break;
            }
        }

        return written;
    }

    private static float Read(ReadOnlySpan<byte> frame, int channel, SoundCardFormat format)
    {
        var size = format.BitsPerSample / 8;
        var s = frame.Slice(channel * size, size);
        return (format.IsFloat, format.BitsPerSample) switch
        {
            (true, 32) => BitConverter.ToSingle(s),
            (true, 64) => (float)BitConverter.ToDouble(s),
            (false, 8) => (s[0] - 128) / 128f,
            (false, 16) => BitConverter.ToInt16(s) / 32768f,
            (false, 24) => ((s[0] << 8) | (s[1] << 16) | (s[2] << 24)) / 2147483648f,
            (false, 32) => BitConverter.ToInt32(s) / 2147483648f,
            _ => 0f,
        };
    }
}
