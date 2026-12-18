using System.Net;
using System.Text;
using FlexDecoder.Signal.Vita;

namespace FlexDecoder.Signal.Flex;

/// <summary>A FlexRadio found by its discovery broadcast.</summary>
public sealed record FlexRadioInfo(
    IPAddress Address,
    int ApiPort,
    string Model,
    string Serial,
    string Version,
    string Name,
    string Callsign,
    IReadOnlyDictionary<string, string> Fields)
{
    /// <summary>FlexRadio's discovery packets: VITA-49 extension data, stream ID 0x800, class word 0x534CFFFF.</summary>
    public const uint DiscoveryStreamId = 0x800;

    public const uint DiscoveryClassIdLow = 0x534CFFFF;

    public const int DefaultApiPort = 4992;

    public string DisplayName => string.IsNullOrEmpty(Name) ? $"{Model} {Serial}" : $"{Name} ({Model})";

    /// <summary>
    /// Parses a discovery datagram: a VITA-49 packet whose payload is space-separated
    /// key=value text such as <c>model=FLEX-6600 serial=1234 version=3.4.23 name=MyRadio ip=192.168.1.50 port=4992</c>.
    /// </summary>
    public static bool TryParseDiscovery(ReadOnlyMemory<byte> datagram, IPAddress sender, out FlexRadioInfo? info)
    {
        info = null;
        if (!Vita49Packet.TryParse(datagram, out var packet)
            || packet.StreamId != DiscoveryStreamId
            || packet.ClassIdLow != DiscoveryClassIdLow)
        {
            return false;
        }

        var text = Encoding.ASCII.GetString(packet.Payload.Span).TrimEnd('\0', ' ');
        var fields = ParseKeyValues(text);
        if (!fields.ContainsKey("model") && !fields.ContainsKey("serial"))
        {
            return false;
        }

        var address = fields.TryGetValue("ip", out var ipText) && IPAddress.TryParse(ipText, out var ip) ? ip : sender;
        var port = fields.TryGetValue("port", out var portText) && int.TryParse(portText, out var p) ? p : DefaultApiPort;

        info = new FlexRadioInfo(
            address,
            port,
            fields.GetValueOrDefault("model", "FlexRadio"),
            fields.GetValueOrDefault("serial", string.Empty),
            fields.GetValueOrDefault("version", string.Empty),
            fields.GetValueOrDefault("name", fields.GetValueOrDefault("nickname", string.Empty)).Replace('_', ' '),
            fields.GetValueOrDefault("callsign", string.Empty),
            fields);
        return true;
    }

    /// <summary>Parses space-separated <c>key=value</c> pairs; tokens without '=' are ignored.</summary>
    public static Dictionary<string, string> ParseKeyValues(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0)
            {
                result[token[..eq]] = token[(eq + 1)..];
            }
        }

        return result;
    }
}
