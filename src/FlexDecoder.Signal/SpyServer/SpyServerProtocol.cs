using System.Buffers.Binary;
using System.Text;

namespace FlexDecoder.Signal.SpyServer;

/// <summary>A failure talking to a SpyServer.</summary>
public sealed class SpyServerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The receiver behind a SpyServer, from its device-info message.</summary>
public sealed record SpyServerDeviceInfo(
    int DeviceType,
    uint Serial,
    int MaximumSampleRate,
    int MaximumBandwidth,
    int DecimationStageCount,
    int GainStageCount,
    int MaximumGainIndex,
    long MinimumFrequency,
    long MaximumFrequency,
    int Resolution,
    int MinimumIqDecimation,
    int ForcedIqFormat)
{
    public string DeviceName => DeviceType switch
    {
        1 => "Airspy R2/Mini",
        2 => "Airspy HF+",
        3 => "RTL-SDR",
        _ => "no device",
    };

    /// <summary>The I/Q rates the server allows this client: the full rate halved once per decimation stage, from the owner's minimum.</summary>
    public IReadOnlyList<(int Decimation, int Rate)> IqRates =>
        [.. Enumerable.Range(MinimumIqDecimation, Math.Max(0, DecimationStageCount - MinimumIqDecimation + 1))
            .Select(d => (d, MaximumSampleRate >> d))
            .Where(r => r.Item2 >= 1000)];
}

/// <summary>What the server says about this client's place: whether it controls the receiver, and where it may tune.</summary>
public sealed record SpyServerClientSync(
    bool CanControl,
    int Gain,
    long DeviceCenterFrequency,
    long IqCenterFrequency,
    long MinimumIqCenterFrequency,
    long MaximumIqCenterFrequency);

/// <summary>
/// SpyServer's TCP protocol (version 2.0, as Airspy's SDR# client and the open-source clients
/// speak it): little-endian, commands of an 8-byte header (type, body size) and messages of a
/// 20-byte header (protocol, type, stream, sequence, body size).
/// </summary>
public static class SpyServerProtocol
{
    public const int DefaultPort = 5555;
    public const uint ProtocolVersion = (2u << 24) | (0u << 16) | 1700u;
    public const int MessageHeaderLength = 20;
    public const int MaxBodyLength = 1 << 20;

    public const uint CommandHello = 0;
    public const uint CommandSetSetting = 2;

    public const uint SettingStreamingMode = 0;
    public const uint SettingStreamingEnabled = 1;
    public const uint SettingGain = 2;
    public const uint SettingIqFormat = 100;
    public const uint SettingIqFrequency = 101;
    public const uint SettingIqDecimation = 102;

    public const uint StreamModeIqOnly = 1;

    public const int FormatUInt8 = 1;
    public const int FormatInt16 = 2;
    public const int FormatInt24 = 3;
    public const int FormatFloat = 4;

    public const int MessageDeviceInfo = 0;
    public const int MessageClientSync = 1;
    public const int MessageUInt8Iq = 100;
    public const int MessageInt16Iq = 101;
    public const int MessageInt24Iq = 102;
    public const int MessageFloatIq = 103;

    public static string FormatName(int format) => format switch
    {
        FormatUInt8 => "8-bit",
        FormatInt16 => "16-bit",
        FormatInt24 => "24-bit",
        FormatFloat => "float",
        _ => $"format {format}",
    };

    public static int BytesPerPair(int format) => format switch
    {
        FormatUInt8 => 2,
        FormatInt16 => 4,
        FormatInt24 => 6,
        FormatFloat => 8,
        _ => 0,
    };

    public static byte[] Command(uint type, ReadOnlySpan<byte> body)
    {
        var bytes = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, type);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)body.Length);
        body.CopyTo(bytes.AsSpan(8));
        return bytes;
    }

    public static byte[] Hello(string clientName)
    {
        var name = Encoding.ASCII.GetBytes(clientName);
        var body = new byte[4 + name.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body, ProtocolVersion);
        name.CopyTo(body, 4);
        return Command(CommandHello, body);
    }

    public static byte[] SetSetting(uint setting, uint value)
    {
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body, setting);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], value);
        return Command(CommandSetSetting, body);
    }

    /// <summary>A message header: the type is in the low 16 bits of its type field.</summary>
    public readonly record struct MessageHeader(uint Protocol, int Type, uint StreamType, uint Sequence, int BodyLength);

    public static MessageHeader ReadHeader(ReadOnlySpan<byte> header) => new(
        BinaryPrimitives.ReadUInt32LittleEndian(header),
        (int)(BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) & 0xFFFF),
        BinaryPrimitives.ReadUInt32LittleEndian(header[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(header[12..]),
        (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(header[16..]), int.MaxValue));

    public static SpyServerDeviceInfo ReadDeviceInfo(ReadOnlySpan<byte> body)
    {
        if (body.Length < 48)
        {
            throw new SpyServerException("The server's device information was cut short.");
        }

        var u = Words(body, 12);
        return new SpyServerDeviceInfo((int)u[0], u[1], (int)u[2], (int)u[3], (int)u[4], (int)u[5], (int)u[6], u[7], u[8], (int)u[9], (int)u[10], (int)u[11]);
    }

    public static SpyServerClientSync ReadClientSync(ReadOnlySpan<byte> body)
    {
        if (body.Length < 36)
        {
            throw new SpyServerException("The server's client information was cut short.");
        }

        var u = Words(body, 9);
        return new SpyServerClientSync(u[0] != 0, (int)u[1], u[2], u[3], u[5], u[6]);
    }

    private static uint[] Words(ReadOnlySpan<byte> body, int count)
    {
        var words = new uint[count];
        for (var i = 0; i < count; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(4 * i)..]);
        }

        return words;
    }

    /// <summary>Converts an I/Q message body in <paramref name="format"/> to interleaved floats (±1.0); returns the floats written.</summary>
    public static int ConvertIq(ReadOnlySpan<byte> body, int format, Span<float> output)
    {
        var pairs = BytesPerPair(format) is var b and > 0 ? body.Length / b : 0;
        var n = Math.Min(2 * pairs, output.Length & ~1);
        switch (format)
        {
            case FormatUInt8:
                for (var i = 0; i < n; i++)
                {
                    output[i] = (body[i] - 128) * (1f / 128f);
                }

                break;
            case FormatInt16:
                for (var i = 0; i < n; i++)
                {
                    output[i] = BinaryPrimitives.ReadInt16LittleEndian(body[(2 * i)..]) * (1f / 32768f);
                }

                break;
            case FormatInt24:
                for (var i = 0; i < n; i++)
                {
                    var p = 3 * i;
                    output[i] = ((sbyte)body[p + 2] << 16 | body[p + 1] << 8 | body[p]) * (1f / 8388608f);
                }

                break;
            case FormatFloat:
                for (var i = 0; i < n; i++)
                {
                    output[i] = BinaryPrimitives.ReadSingleLittleEndian(body[(4 * i)..]);
                }

                break;
            default:
                return 0;
        }

        return n;
    }

    /// <summary>The decimation whose rate is the widest at or below <paramref name="maxRate"/> (0: the widest allowed), else the narrowest allowed.</summary>
    public static (int Decimation, int Rate)? ChooseRate(SpyServerDeviceInfo device, int maxRate)
    {
        var rates = device.IqRates;
        if (rates.Count == 0)
        {
            return null;
        }

        return maxRate <= 0
            ? rates.MaxBy(r => r.Rate)
            : rates.Where(r => r.Rate <= maxRate).OrderByDescending(r => r.Rate).Cast<(int, int)?>().FirstOrDefault() ?? rates.MinBy(r => r.Rate);
    }

    /// <summary>Reads "host", "host:port" or "sdr://host:port" (as the directory lists servers).</summary>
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
            text = "sdr://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.Host.Contains(' '))
        {
            return false;
        }

        host = uri.Host;
        port = uri.Port > 0 ? uri.Port : DefaultPort;
        return true;
    }
}
