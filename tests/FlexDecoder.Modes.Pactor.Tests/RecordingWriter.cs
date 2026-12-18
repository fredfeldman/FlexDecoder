using System.Text.Json;

namespace FlexDecoder.Modes.Pactor.Tests;

/// <summary>
/// Writes a generated 24 kHz recording (.cf32 and its .json sidecar) holding a PACTOR-I ARQ link
/// and an FEC bulletin on 14105.0 kHz, for a run through fdscan:
/// <c>fdscan pactor.cf32 14105 --mode pactor --raw</c>. Only when FD_PACTOR_RECORDING names the
/// .cf32 file to write; otherwise it does nothing.
/// </summary>
public sealed class RecordingWriter
{
    private const double Rate = 24_000;
    private const double CentreHz = 14_100_000;
    private const double ChannelOffsetHz = 5_000;

    [Fact]
    public void Write_recording_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FD_PACTOR_RECORDING") is not { Length: > 0 } path)
        {
            return;
        }

        var link = PactorEncoder.ArqExchange(
            "DL0ABC",
            "Good morning from the master station. Weather here is fine, 12 degrees.\r\nPlease send the list.\r\n",
            "Roger, list follows tomorrow. 73.\r\n",
            lostPackets: [1],
            masterHz: ChannelOffsetHz,
            slaveHz: ChannelOffsetHz + 25,
            slaveAmplitude: 0.5).ToIq(Rate);
        var fec = PactorEncoder.Fec("CQ CQ CQ de DL0PTR DL0PTR pse k\r\n", 100, 2, centreHz: ChannelOffsetHz).ToIq(Rate);
        var gap = new float[(int)(5 * Rate) * 2];
        float[] iq = [.. link, .. gap, .. fec, .. gap];

        var random = new Random(7);
        const double noise = 0.7; // about +9 dB SNR in 3 kHz for the master station
        var bytes = new byte[iq.Length * 4];
        for (var i = 0; i < iq.Length; i++)
        {
            var g = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            BitConverter.TryWriteBytes(bytes.AsSpan(4 * i), (float)(0.1 * (iq[i] + (noise * g))));
        }

        File.WriteAllBytes(path, bytes);
        var sidecar = new
        {
            SampleRate = Rate,
            CenterFrequencyHz = CentreHz,
            StartedAt = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero),
            Source = "generated PACTOR-I test recording",
            SampleFormat = "cf32le",
        };
        File.WriteAllText(Path.ChangeExtension(path, ".json"), JsonSerializer.Serialize(sidecar, new JsonSerializerOptions { WriteIndented = true }));
    }
}
