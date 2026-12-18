using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace FlexDecoder.Signal.Kiwi;

/// <summary>A frame from a KiwiSDR's sound stream.</summary>
public abstract record KiwiFrame;

/// <summary>"MSG": name=value parameters (values still URL-encoded where the Kiwi encodes them).</summary>
public sealed record KiwiMessage(IReadOnlyList<KeyValuePair<string, string?>> Parameters) : KiwiFrame;

/// <summary>"SND" in IQ mode: interleaved I, Q floats (±1.0 full scale).</summary>
/// <param name="Flags">SND flags (ADC overflow 0x02, stereo 0x08, compressed 0x10, little endian 0x80).</param>
/// <param name="Sequence">Frame sequence number.</param>
/// <param name="RssiDbm">S-meter reading, dBm.</param>
/// <param name="Samples">Interleaved I, Q.</param>
public sealed record KiwiSound(byte Flags, uint Sequence, double RssiDbm, float[] Samples) : KiwiFrame
{
    public bool AdcOverflow => (Flags & KiwiProtocol.FlagAdcOverflow) != 0;
}

/// <summary>Any other tag (waterfall, extensions): not used.</summary>
public sealed record KiwiOtherFrame(string Tag) : KiwiFrame;

/// <summary>
/// The KiwiSDR WebSocket protocol, as the reference client (kiwiclient, kiwi/client.py v1.11)
/// speaks it: text "SET …" commands from the client, binary frames with a 3-byte tag from the
/// Kiwi.
/// </summary>
public static class KiwiProtocol
{
    public const int DefaultPort = 8073;
    public const byte FlagAdcOverflow = 0x02;
    public const byte FlagStereo = 0x08;
    public const byte FlagCompressed = 0x10;
    public const byte FlagLittleEndian = 0x80;

    private const int SndHeaderBytes = 7;
    private const int GpsHeaderBytes = 10;

    /// <summary>Path of the sound stream: a timestamp, then SND.</summary>
    public static Uri SoundUri(string host, int port, long timestamp) => new($"ws://{host}:{port}/{timestamp}/SND");

    public static KiwiFrame Parse(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 3)
        {
            return new KiwiOtherFrame("");
        }

        var tag = Encoding.ASCII.GetString(frame[..3]);
        var body = frame[3..];
        return tag switch
        {
            // MSG bodies start with one byte (a space) before the parameters.
            "MSG" => ParseMessage(body.Length > 0 ? Encoding.UTF8.GetString(body[1..]) : ""),
            "SND" => ParseSound(body),
            _ => new KiwiOtherFrame(tag),
        };
    }

    public static KiwiMessage ParseMessage(string body)
    {
        var parameters = new List<KeyValuePair<string, string?>>();
        foreach (var pair in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            parameters.Add(eq < 0 ? new(pair, null) : new(pair[..eq], pair[(eq + 1)..]));
        }

        return new KiwiMessage(parameters);
    }

    private static KiwiFrame ParseSound(ReadOnlySpan<byte> body)
    {
        if (body.Length < SndHeaderBytes)
        {
            return new KiwiOtherFrame("SND");
        }

        var flags = body[0];
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(body[1..5]);
        var smeter = BinaryPrimitives.ReadUInt16BigEndian(body[5..7]);
        var data = body[SndHeaderBytes..];
        if ((flags & FlagStereo) == 0 || (flags & FlagCompressed) != 0)
        {
            // Mono or compressed audio: not what an IQ stream sends.
            return new KiwiSound(flags, sequence, (0.1 * smeter) - 127, []);
        }

        data = data.Length >= GpsHeaderBytes ? data[GpsHeaderBytes..] : [];
        var count = data.Length / 2 & ~1;
        var samples = new float[count];
        var little = (flags & FlagLittleEndian) != 0;
        for (var k = 0; k < count; k++)
        {
            var s = data.Slice(2 * k, 2);
            samples[k] = (little ? BinaryPrimitives.ReadInt16LittleEndian(s) : BinaryPrimitives.ReadInt16BigEndian(s)) / 32768f;
        }

        return new KiwiSound(flags, sequence, (0.1 * smeter) - 127, samples);
    }

    /// <summary>"SET auth": "kiwi" without a password, "prot" (a protected channel) with one.</summary>
    public static string Auth(string? password) =>
        string.IsNullOrEmpty(password) ? "SET auth t=kiwi p=" : $"SET auth t=prot p={Uri.EscapeDataString(password)}";

    public static string AudioRateOk(int audioRate) => $"SET AR OK in={audioRate} out=44100";

    public static string Ident(string name) => $"SET ident_user={Uri.EscapeDataString(name)}";

    /// <summary>IQ mode centred on <paramref name="centerHz"/>, passing ±<paramref name="halfWidthHz"/>.</summary>
    public static string IqMode(double centerHz, int halfWidthHz) =>
        string.Create(CultureInfo.InvariantCulture, $"SET mod=iq low_cut={-halfWidthHz} high_cut={halfWidthHz} freq={centerHz / 1e3:0.000}");

    /// <summary>AGC on, or a fixed manual gain (dB) with AGC off; the rest as kiwiclient's defaults.</summary>
    public static string Agc(bool on, int manualGainDb) =>
        $"SET agc={(on ? 1 : 0)} hang=0 thresh=-100 slope=6 decay=1000 manGain={manualGainDb}";

    public const string Compression = "SET compression=0";
    public const string Squelch = "SET squelch=0 max=0";
    public const string GenAttn = "SET genattn=0";
    public const string Gen = "SET gen=0 mix=-1";
    public const string Keepalive = "SET keepalive";

    /// <summary>Half the passband for a Kiwi IQ rate: ±5 kHz at 12 kHz (as kiwiclient), ±9 kHz in the 20.25 kHz mode.</summary>
    public static int HalfWidthFor(double sampleRate) => sampleRate > 15_000 ? 9_000 : 5_000;

    /// <summary>
    /// Reads "host", "host:port" or a pasted URL ("http://host:port/…"), port 8073 by default.
    /// Returns false when it is not an address.
    /// </summary>
    public static bool TryParseAddress(string? text, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.Host.Contains(' '))
        {
            return false;
        }

        host = uri.Host;
        port = uri.IsDefaultPort ? DefaultPort : uri.Port;
        return true;
    }
}
