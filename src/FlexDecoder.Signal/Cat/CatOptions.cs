using System.Globalization;

namespace FlexDecoder.Signal.Cat;

/// <summary>How the app talks to the radio.</summary>
public enum CatKind
{
    /// <summary>No CAT: the radio is tuned by hand.</summary>
    None,

    /// <summary>Hamlib's rigctld, over TCP.</summary>
    Rigctld,

    /// <summary>The Kenwood command set on a serial port (Kenwood, Elecraft, FlexRadio CAT, QRP Labs …).</summary>
    Kenwood,

    /// <summary>Icom's CI-V protocol on a serial port (the IC-9700's USB CI-V port, or a CI-V interface).</summary>
    Icom,
}

/// <summary>Which CAT link a source uses.</summary>
/// <param name="Kind">rigctld, Kenwood serial, Icom CI-V, or none.</param>
/// <param name="Address">rigctld: "host" or "host:port". Kenwood and Icom: the serial port ("COM5").</param>
/// <param name="BaudRate">Kenwood and Icom: the port speed set in the radio's menu.</param>
/// <param name="CivAddress">Icom: the radio's CI-V address (the IC-9700's is A2h).</param>
public sealed record CatOptions(CatKind Kind, string Address, int BaudRate = CatOptions.DefaultBaudRate, byte CivAddress = IcomCivClient.Ic9700Address)
{
    public const int DefaultBaudRate = 9600;

    /// <summary>Speeds offered for serial CAT.</summary>
    public static IReadOnlyList<int> BaudRates { get; } = [4800, 9600, 19200, 38400, 57600, 115200];

    /// <summary>Null when these options can make a link, else why not.</summary>
    public string? Problem => Kind switch
    {
        CatKind.None => null,
        CatKind.Rigctld when !RigctldClient.TryParseAddress(Address, out _, out _) => $"\"{Address}\" is not a rigctld address (host or host:port).",
        CatKind.Kenwood or CatKind.Icom when !IsSerialPortName(Address) => $"\"{Address}\" is not a serial port (COM1, COM5 …).",
        CatKind.Kenwood or CatKind.Icom when BaudRate <= 0 => $"{BaudRate} Bd is not a port speed.",
        CatKind.Icom when CivAddress is 0x00 or IcomCivClient.ControllerAddress or >= 0xF0 => $"{CivAddress:X2}h is not a radio's CI-V address.",
        _ => null,
    };

    /// <summary>Parses a CI-V address typed as "A2", "A2h" or "0xA2". False for anything else.</summary>
    public static bool TryParseCivAddress(string? text, out byte address)
    {
        address = 0;
        var t = text?.Trim() ?? "";
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            t = t[2..];
        }
        else if (t.EndsWith('h') || t.EndsWith('H'))
        {
            t = t[..^1];
        }

        return t.Length is 1 or 2 && byte.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
    }

    private static bool IsSerialPortName(string? name) =>
        name?.Trim() is { Length: > 3 } n && n.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && n[3..].All(char.IsAsciiDigit);

    /// <summary>The link these options describe, or null for none. Throws <see cref="ArgumentException"/> when <see cref="Problem"/> is set.</summary>
    public IRigControl? Create()
    {
        if (Problem is { } problem)
        {
            throw new ArgumentException(problem);
        }

        switch (Kind)
        {
            case CatKind.Rigctld:
                RigctldClient.TryParseAddress(Address, out var host, out var port);
                return new RigctldClient(host, port);
            case CatKind.Kenwood:
                return new KenwoodCatClient(Address.Trim().ToUpperInvariant(), BaudRate);
            case CatKind.Icom:
                return new IcomCivClient(Address.Trim().ToUpperInvariant(), BaudRate, CivAddress);
            default:
                return null;
        }
    }
}
