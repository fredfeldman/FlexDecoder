using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace FlexDecoder.Signal.SoundCard;

/// <summary>Capture through Windows' WASAPI, shared mode, in the format Windows mixes at (set in Sound settings).</summary>
public sealed class WasapiSoundCardDriver : ISoundCardDriver
{
    private static readonly Guid IeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    public static WasapiSoundCardDriver Instance { get; } = new();

    public IReadOnlyList<SoundCardDeviceInfo> ListDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = new List<SoundCardDeviceInfo>();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    devices.Add(new SoundCardDeviceInfo(device.ID, device.FriendlyName));
                }
            }

            return devices;
        }
        catch (COMException ex)
        {
            throw new SoundCardException($"Windows could not list the sound cards: {ex.Message}", ex);
        }
    }

    public ISoundCardCapture Open(string? id)
    {
        MMDevice? device = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = string.IsNullOrEmpty(id)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                : enumerator.GetDevice(id);
            return new Capture(device);
        }
        catch (COMException ex)
        {
            device?.Dispose();
            throw new SoundCardException(string.IsNullOrEmpty(id)
                ? "There is no default recording device."
                : $"The sound card could not be opened (unplugged or disabled?): {ex.Message}", ex);
        }
    }

    internal static SoundCardFormat ToFormat(WaveFormat format)
    {
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format is WaveFormatExtensible extensible && extensible.SubFormat == IeeeFloat);
        return new SoundCardFormat(format.SampleRate, format.Channels, format.BitsPerSample, isFloat);
    }

    // WasapiCapture is marked obsolete in NAudio 3 in favour of WasapiRecorder; it still works and
    // is the long-proven path, so it stays until WasapiRecorder can be checked on real devices.
#pragma warning disable CS0618
    private sealed class Capture : ISoundCardCapture
    {
        private readonly MMDevice _device;
        private readonly WasapiCapture _capture;

        public Capture(MMDevice device)
        {
            _device = device;
            Name = device.FriendlyName;
            _capture = new WasapiCapture(device, true, 50);
            Format = ToFormat(_capture.WaveFormat);
            _capture.DataAvailable += (_, e) => DataAvailable?.Invoke(new ReadOnlyMemory<byte>(e.Buffer, 0, e.BytesRecorded));
            _capture.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
        }

        public string Name { get; }

        public SoundCardFormat Format { get; }

        public event Action<ReadOnlyMemory<byte>>? DataAvailable;

        public event Action<Exception?>? Stopped;

        public void Start()
        {
            try
            {
                _capture.StartRecording();
            }
            catch (COMException ex)
            {
                throw new SoundCardException($"{Name} would not start recording (in use exclusively by another program?): {ex.Message}", ex);
            }
        }

        public void Stop()
        {
            try
            {
                _capture.StopRecording();
            }
            catch (COMException)
            {
                // Already gone with the device.
            }
        }

        public void Dispose()
        {
            _capture.Dispose();
            _device.Dispose();
        }
    }
#pragma warning restore CS0618
}
