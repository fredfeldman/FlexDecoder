using System.Globalization;

namespace FlexDecoder.Signal.Flex;

public enum FlexApiLineKind
{
    Unknown,
    Version,
    Handle,
    Reply,
    Status,
    Message,
}

/// <summary>
/// One line from the SmartSDR TCP API:
/// <c>V1.4.0.0</c>, <c>H6F4EC23D</c>, <c>R12|0|message</c>, <c>S6F4EC23D|status text</c>, <c>M10000001|text</c>.
/// </summary>
public readonly record struct FlexApiLine(FlexApiLineKind Kind, string Text, uint Number = 0, uint Code = 0)
{
    /// <summary>For replies: true when the response code is 0 (success).</summary>
    public bool IsSuccess => Code == 0;

    public static FlexApiLine Parse(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return new FlexApiLine(FlexApiLineKind.Unknown, line ?? string.Empty);
        }

        var body = line[1..];
        switch (line[0])
        {
            case 'V':
                return new FlexApiLine(FlexApiLineKind.Version, body);

            case 'H':
                return uint.TryParse(body, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var handle)
                    ? new FlexApiLine(FlexApiLineKind.Handle, body, handle)
                    : new FlexApiLine(FlexApiLineKind.Unknown, line);

            case 'R':
            {
                // R<seq>|<hex code>|<message>[|<debug>]
                var parts = body.Split('|', 3);
                if (parts.Length >= 2
                    && uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq)
                    && uint.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                {
                    var message = parts.Length == 3 ? parts[2] : string.Empty;
                    return new FlexApiLine(FlexApiLineKind.Reply, message, seq, code);
                }

                return new FlexApiLine(FlexApiLineKind.Unknown, line);
            }

            case 'S':
            case 'M':
            {
                var bar = body.IndexOf('|');
                if (bar > 0 && uint.TryParse(body[..bar], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number))
                {
                    return new FlexApiLine(line[0] == 'S' ? FlexApiLineKind.Status : FlexApiLineKind.Message, body[(bar + 1)..], number);
                }

                return new FlexApiLine(FlexApiLineKind.Unknown, line);
            }

            default:
                return new FlexApiLine(FlexApiLineKind.Unknown, line);
        }
    }

    /// <summary>
    /// Reads an ID such as <c>0x40000000</c> or <c>40000000</c> (hex) from the start of a reply
    /// message. Returns null if there is none.
    /// </summary>
    public static uint? ParseLeadingHexId(string text)
    {
        var token = text.Split([',', ' ', '|'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null)
        {
            return null;
        }

        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            token = token[2..];
        }

        return uint.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ? id : null;
    }
}

/// <summary>The radio's answer to one command.</summary>
public sealed record FlexReply(uint Code, string Message)
{
    public bool IsSuccess => Code == 0;

    public override string ToString() => IsSuccess ? $"OK {Message}" : $"error 0x{Code:X8} {Message}";
}
