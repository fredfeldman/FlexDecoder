using FlexDecoder.Modes.Acars.Fans;

namespace FlexDecoder.Modes.Acars;

/// <summary>ARINC 622 application identifiers (IMI) carried in ACARS text.</summary>
public enum Arinc622Imi
{
    /// <summary>FANS-1/A CPDLC message.</summary>
    At1,

    /// <summary>FANS-1/A CPDLC connect request.</summary>
    Cr1,

    /// <summary>FANS-1/A CPDLC connect confirm.</summary>
    Cc1,

    /// <summary>FANS-1/A CPDLC disconnect request.</summary>
    Dr1,

    /// <summary>ADS-C message.</summary>
    Ads,

    /// <summary>ADS-C disconnect request.</summary>
    Dis,
}

/// <summary>
/// An ARINC 622 ATS application message: ground address, IMI, aircraft registration and a
/// hex-encoded binary payload protected by a CRC. Carries ADS-C (ARINC 745) or FANS-1/A CPDLC
/// (RTCA DO-258). Formats follow libacars (MIT) and the ARINC specifications.
/// </summary>
public sealed record Arinc622Message(
    Arinc622Imi Imi,
    string GroundAddress,
    string Registration,
    bool CrcOk,
    byte[] Payload,
    AdscMessage? Adsc,
    CpdlcMessage? Cpdlc)
{
    public string ImiText => Imi switch
    {
        Arinc622Imi.At1 => "CPDLC",
        Arinc622Imi.Cr1 => "CPDLC connect request",
        Arinc622Imi.Cc1 => "CPDLC connect confirm",
        Arinc622Imi.Dr1 => "CPDLC disconnect request",
        Arinc622Imi.Ads => "ADS-C",
        Arinc622Imi.Dis => "ADS-C disconnect",
        _ => Imi.ToString(),
    };

    /// <summary>Registration without leading dots or spaces.</summary>
    public string Tail => Registration.Trim().TrimStart('.');
}

public static class Arinc622
{
    private static readonly (string Text, Arinc622Imi Imi)[] Imis =
    [
        (".AT1", Arinc622Imi.At1), (".CR1", Arinc622Imi.Cr1), (".CC1", Arinc622Imi.Cc1),
        (".DR1", Arinc622Imi.Dr1), (".ADS", Arinc622Imi.Ads), (".DIS", Arinc622Imi.Dis),
    ];

    /// <summary>ACARS labels that carry ARINC 622 messages.</summary>
    public static bool IsArinc622Label(string label) => label is "A6" or "AA" or "B6" or "BA" or "H1";

    /// <summary>
    /// Parses ACARS message text (after any H1 sublabel and MFI) as an ARINC 622 message;
    /// null if it is not one. <paramref name="downlink"/> selects the ADS-C / CPDLC syntax.
    /// </summary>
    public static Arinc622Message? Parse(string text, bool downlink)
    {
        var t = text.StartsWith('/') ? text[1..] : text;
        foreach (var (imiText, imi) in Imis)
        {
            var at = t.IndexOf(imiText, StringComparison.Ordinal);
            if (at is not (7 or 4) || !IsUpperAlnum(t.AsSpan(0, at)))
            {
                continue;
            }

            var ground = t[..at];
            var body = t[(at + 1)..]; // IMI, registration, hex
            if (body.Length < 3 + 7 + 4)
            {
                return null;
            }

            var registration = body.Substring(3, 7);
            var hex = body[10..].TrimEnd();
            if (hex.Length % 2 != 0 || !IsHex(hex))
            {
                hex = new string([.. hex.TakeWhile(Uri.IsHexDigit)]);
                hex = hex[..(hex.Length & ~1)];
            }

            var bytes = Convert.FromHexString(hex);
            if (bytes.Length < 2)
            {
                return null;
            }

            var check = new byte[10 + bytes.Length];
            for (var i = 0; i < 10; i++)
            {
                check[i] = (byte)body[i];
            }

            bytes.CopyTo(check, 10);
            var crcOk = Crc16Arinc(check) == 0x1D0F;
            var payload = bytes[..^2];

            AdscMessage? adsc = null;
            CpdlcMessage? cpdlc = null;
            switch (imi)
            {
                case Arinc622Imi.Ads or Arinc622Imi.Dis:
                    adsc = Adsc.Parse(payload, downlink, imi == Arinc622Imi.Dis);
                    break;
                default:
                    cpdlc = Cpdlc.Decode(payload, downlink);
                    break;
            }

            return new Arinc622Message(imi, ground, registration, crcOk, payload, adsc, cpdlc);
        }

        return null;
    }

    /// <summary>
    /// Strips the H1 sublabel ("- #XX" uplink, "#XXB" downlink) and MFI ("/XX ") that precede
    /// an ARINC 622 message, as ARINC 620 defines them.
    /// </summary>
    public static string StripSublabelAndMfi(string label, string text, bool downlink)
    {
        if (label != "H1")
        {
            return text;
        }

        var at = 0;
        if (!downlink && text.Length >= 5 && text.StartsWith("- #", StringComparison.Ordinal))
        {
            at = 5;
        }
        else if (downlink && text.Length >= 4 && text[0] == '#' && text[3] == 'B')
        {
            at = 4;
        }
        else
        {
            return text;
        }

        if (text.Length - at >= 4 && text[at] == '/' && text[at + 3] == ' ')
        {
            at += 4;
        }

        return text[at..];
    }

    /// <summary>The ARINC 622 CRC-16 (as libacars computes it); over data and CRC it gives 0x1D0F.</summary>
    internal static ushort Crc16Arinc(ReadOnlySpan<byte> data, ushort crc = 0xFFFF)
    {
        foreach (var b in data)
        {
            crc = (ushort)((crc << 8) ^ Table[((crc >> 8) ^ b) & 0xFF]);
        }

        return crc;
    }

    private static bool IsUpperAlnum(ReadOnlySpan<char> s)
    {
        foreach (var c in s)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHex(string s) => s.All(Uri.IsHexDigit);

    private static readonly ushort[] Table =
    [
        0x0000, 0x1021, 0x2042, 0x3063, 0x4084, 0x50A5, 0x60C6, 0x70E7,
        0x8108, 0x9129, 0xA14A, 0xB16B, 0xC18C, 0xD1AD, 0xE1CE, 0xF1EF,
        0x1231, 0x0210, 0x3273, 0x2252, 0x52B5, 0x4294, 0x72F7, 0x62D6,
        0x9339, 0x8318, 0xB37B, 0xA35A, 0xD3BD, 0xC39C, 0xF3FF, 0xE3DE,
        0x2462, 0x3443, 0x0420, 0x1401, 0x64E6, 0x74C7, 0x44A4, 0x5485,
        0xA56A, 0xB54B, 0x8528, 0x9509, 0xE5EE, 0xF5CF, 0xC5AC, 0xD58D,
        0x3653, 0x2672, 0x1611, 0x0630, 0x76D7, 0x66F6, 0x5695, 0x46B4,
        0xB75B, 0xA77A, 0x9719, 0x8738, 0xF7DF, 0xE7FE, 0xD79D, 0xC7BC,
        0x48C4, 0x58E5, 0x6886, 0x78A7, 0x0840, 0x1861, 0x2802, 0x3823,
        0xC9CC, 0xD9ED, 0xE98E, 0xF9AF, 0x8948, 0x9969, 0xA90A, 0xB92B,
        0x5AF5, 0x4AD4, 0x7AB7, 0x6A96, 0x1A71, 0x0A50, 0x3A33, 0x2A12,
        0xDBFD, 0xCBDC, 0xFBBF, 0xEB9E, 0x9B79, 0x8B58, 0xBB3B, 0xAB1A,
        0x6CA6, 0x7C87, 0x4CE4, 0x5CC5, 0x2C22, 0x3C03, 0x0C60, 0x1C41,
        0xEDAE, 0xFD8F, 0xCDEC, 0xDDCD, 0xAD2A, 0xBD0B, 0x8D68, 0x9D49,
        0x7E97, 0x6EB6, 0x5ED5, 0x4EF4, 0x3E13, 0x2E32, 0x1E51, 0x0E70,
        0xFF9F, 0xEFBE, 0xDFDD, 0xCFFC, 0xBF1B, 0xAF3A, 0x9F59, 0x8F78,
        0x9188, 0x81A9, 0xB1CA, 0xA1EB, 0xD10C, 0xC12D, 0xF14E, 0xE16F,
        0x1080, 0x00A1, 0x30C2, 0x20E3, 0x5004, 0x4025, 0x7046, 0x6067,
        0x83B9, 0x9398, 0xA3FB, 0xB3DA, 0xC33D, 0xD31C, 0xE37F, 0xF35E,
        0x02B1, 0x1290, 0x22F3, 0x32D2, 0x4235, 0x5214, 0x6277, 0x7256,
        0xB5EA, 0xA5CB, 0x95A8, 0x8589, 0xF56E, 0xE54F, 0xD52C, 0xC50D,
        0x34E2, 0x24C3, 0x14A0, 0x0481, 0x7466, 0x6447, 0x5424, 0x4405,
        0xA7DB, 0xB7FA, 0x8799, 0x97B8, 0xE75F, 0xF77E, 0xC71D, 0xD73C,
        0x26D3, 0x36F2, 0x0691, 0x16B0, 0x6657, 0x7676, 0x4615, 0x5634,
        0xD94C, 0xC96D, 0xF90E, 0xE92F, 0x99C8, 0x89E9, 0xB98A, 0xA9AB,
        0x5844, 0x4865, 0x7806, 0x6827, 0x18C0, 0x08E1, 0x3882, 0x28A3,
        0xCB7D, 0xDB5C, 0xEB3F, 0xFB1E, 0x8BF9, 0x9BD8, 0xABBB, 0xBB9A,
        0x4A75, 0x5A54, 0x6A37, 0x7A16, 0x0AF1, 0x1AD0, 0x2AB3, 0x3A92,
        0xFD2E, 0xED0F, 0xDD6C, 0xCD4D, 0xBDAA, 0xAD8B, 0x9DE8, 0x8DC9,
        0x7C26, 0x6C07, 0x5C64, 0x4C45, 0x3CA2, 0x2C83, 0x1CE0, 0x0CC1,
        0xEF1F, 0xFF3E, 0xCF5D, 0xDF7C, 0xAF9B, 0xBFBA, 0x8FD9, 0x9FF8,
        0x6E17, 0x7E36, 0x4E55, 0x5E74, 0x2E93, 0x3EB2, 0x0ED1, 0x1EF0,
    ];
}
