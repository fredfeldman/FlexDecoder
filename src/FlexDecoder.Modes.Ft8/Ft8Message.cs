using System.Numerics;
using System.Text;

namespace FlexDecoder.Modes.Ft8;

/// <summary>
/// The 77-bit FT8/FT4 message ("77-bit source encoding", Franke, Somerville and Taylor, QEX
/// 2020). Handled: standard messages (i3 = 1, 2: two callsigns and a grid or report), messages
/// with a non-standard callsign (i3 = 4), free text (i3 = 0, n3 = 0) and telemetry (n3 = 5).
/// Other types (contest, DXpedition, field day) are shown as their type.
/// </summary>
public static class Ft8Message
{
    public const int Bits = 77;

    internal const uint NTokens = 2063592;
    internal const uint Max22 = 4194304;
    internal const int MaxGrid4 = 32400;

    private const string LettersSpace = " ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string AlphaNum = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string AlphaNumSpace = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Numeric = "0123456789";
    private const string AlphaNumSpaceSlash = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/";
    private const string FreeText = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ+-./?";

    /// <summary>
    /// Packs "CALL1 CALL2 [R] GRID|REPORT|RRR|RR73|73" or free text (up to 13 characters of
    /// <see cref="FreeText"/>). Returns null when the text cannot be sent.
    /// </summary>
    public static bool[]? Pack(string text, CallsignHashes? hashes = null)
    {
        text = string.Join(' ', text.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var parts = text.Split(' ');
        if (parts.Length >= 2 && parts.Length <= 4 && PackStandard(parts, hashes) is { } standard)
        {
            return standard;
        }

        if (parts.Length is >= 2 and <= 3 && PackNonStandard(parts, hashes) is { } nonStandard)
        {
            return nonStandard;
        }

        return PackFreeText(text);
    }

    private static bool[]? PackStandard(string[] parts, CallsignHashes? hashes)
    {
        // "CQ DX K1ABC FN42": a CQ with a modifier is one field.
        if (parts[0] == "CQ" && parts.Length >= 3 && !LooksLikeCall(parts[1]))
        {
            parts = [$"CQ {parts[1]}", .. parts[2..]];
        }

        var call1 = parts[0];
        var call2 = parts[1];
        var rest = parts[2..];
        var ir = false;
        if (rest.Length == 2 && rest[0] == "R")
        {
            ir = true;
            rest = rest[1..];
        }

        if (rest.Length > 1)
        {
            return null;
        }

        var extra = rest.Length == 1 ? rest[0] : "";
        if (extra.Length >= 2 && extra[0] == 'R' && (extra[1] is '+' or '-'))
        {
            ir = true;
            extra = extra[1..];
        }

        if (PackGrid(extra) is not { } g15)
        {
            return null;
        }

        // A non-standard call goes whole in an i3 = 4 message when there is no grid or report;
        // with one, the standard message carries its 22-bit hash.
        var allowHash = extra.Length > 0 && extra is not ("RRR" or "RR73" or "73");
        if (Pack28(call1, hashes, out var ip1, allowHash || call1.StartsWith("CQ", StringComparison.Ordinal)) is not { } n1
            || Pack28(call2, hashes, out var ip2, allowHash) is not { } n2)
        {
            return null;
        }

        var i3 = call1.EndsWith("/P", StringComparison.Ordinal) || call2.EndsWith("/P", StringComparison.Ordinal) ? 2 : 1;
        var bits = new BitWriter();
        bits.Put(n1, 28);
        bits.Put(ip1 ? 1u : 0, 1);
        bits.Put(n2, 28);
        bits.Put(ip2 ? 1u : 0, 1);
        bits.Put(ir ? 1u : 0, 1);
        bits.Put((uint)g15, 15);
        bits.Put((uint)i3, 3);
        return bits.ToArray();
    }

    /// <summary>
    /// "CQ CALL", or two calls and RRR/RR73/73, where one call is not a standard one: that call
    /// is sent whole (up to 11 characters) and the other as a 12-bit hash (i3 = 4).
    /// </summary>
    private static bool[]? PackNonStandard(string[] parts, CallsignHashes? hashes)
    {
        bool cq;
        string full, other = "";
        var h1 = false;
        var r2 = 0;
        if (parts[0] == "CQ" && parts.Length == 2)
        {
            cq = true;
            full = parts[1];
        }
        else
        {
            cq = false;
            if (parts.Length == 3)
            {
                r2 = parts[2] switch { "RRR" => 1, "RR73" => 2, "73" => 3, _ => -1 };
                if (r2 < 0)
                {
                    return null;
                }
            }

            var firstStandard = PackBaseCall(StripSuffix(parts[0])) is not null;
            var secondStandard = PackBaseCall(StripSuffix(parts[1])) is not null;
            if (firstStandard == secondStandard)
            {
                return null;
            }

            // h1 = 1: the first call is the one sent whole.
            h1 = !firstStandard;
            (full, other) = h1 ? (parts[0], parts[1]) : (parts[1], parts[0]);
        }

        if (full.Length > 11 || PackBaseCall(StripSuffix(full)) is not null && !cq)
        {
            return null;
        }

        ulong c58 = 0;
        foreach (var c in full.PadLeft(11))
        {
            var j = AlphaNumSpaceSlash.IndexOf(c);
            if (j < 0)
            {
                return null;
            }

            c58 = (c58 * 38) + (ulong)j;
        }

        uint h12 = 0;
        if (!cq)
        {
            if (CallsignHashes.Hash22(other) is not { } h22)
            {
                return null;
            }

            h12 = h22 >> 10;
            hashes?.Save(other);
        }

        hashes?.Save(full);
        var bits = new BitWriter();
        bits.Put(h12, 12);
        bits.Put(new BigInteger(c58), 58);
        bits.Put(h1 ? 1u : 0, 1);
        bits.Put((uint)r2, 2);
        bits.Put(cq ? 1u : 0, 1);
        bits.Put(4, 3);
        return bits.ToArray();
    }

    private static string StripSuffix(string call) =>
        call.EndsWith("/P", StringComparison.Ordinal) || call.EndsWith("/R", StringComparison.Ordinal) ? call[..^2] : call;

    private static bool[]? PackFreeText(string text)
    {
        if (text.Length > 13 || text.Any(c => FreeText.IndexOf(c) < 0))
        {
            return null;
        }

        var value = BigInteger.Zero;
        foreach (var c in text.PadRight(13))
        {
            value = (value * 42) + FreeText.IndexOf(c);
        }

        var bits = new BitWriter();
        bits.Put(value, 71);
        bits.Put(0, 3);
        bits.Put(0, 3);
        return bits.ToArray();
    }

    private static bool LooksLikeCall(string s) => s.Any(char.IsAsciiDigit) && s.Any(char.IsAsciiLetter) && s.Length >= 3;

    internal static uint? Pack28(string call, CallsignHashes? hashes, out bool ip, bool allowHash = true)
    {
        ip = false;
        switch (call)
        {
            case "DE":
                return 0;
            case "QRZ":
                return 1;
            case "CQ":
                return 2;
        }

        if (call.StartsWith("CQ ", StringComparison.Ordinal))
        {
            var modifier = call[3..];
            if (modifier.Length == 3 && modifier.All(char.IsAsciiDigit))
            {
                return 3 + uint.Parse(modifier, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (modifier.Length is >= 1 and <= 4 && modifier.All(char.IsAsciiLetterUpper))
            {
                uint n = 0;
                foreach (var c in modifier.PadLeft(4))
                {
                    n = (n * 27) + (uint)LettersSpace.IndexOf(c);
                }

                return 1003 + n;
            }

            return null;
        }

        var baseCall = call;
        if (call.EndsWith("/P", StringComparison.Ordinal) || call.EndsWith("/R", StringComparison.Ordinal))
        {
            ip = true;
            baseCall = call[..^2];
        }

        if (PackBaseCall(baseCall) is { } n28)
        {
            hashes?.Save(call);
            return NTokens + Max22 + n28;
        }

        ip = false;
        if (!allowHash)
        {
            return null;
        }

        if (call.Length is >= 3 and <= 11 && CallsignHashes.Hash22(call) is { } h22)
        {
            hashes?.Save(call);
            return NTokens + h22;
        }

        return null;
    }

    private static uint? PackBaseCall(string call)
    {
        if (call.Length < 3)
        {
            return null;
        }

        var c6 = call switch
        {
            _ when call.StartsWith("3DA0", StringComparison.Ordinal) && call.Length is > 4 and <= 7 => "3D0" + call[4..],
            _ when call.StartsWith("3X", StringComparison.Ordinal) && char.IsAsciiLetter(call[2]) && call.Length <= 7 => "Q" + call[2..],
            _ when char.IsAsciiDigit(call[2]) && call.Length <= 6 => call,
            _ when char.IsAsciiDigit(call[1]) && call.Length <= 5 => " " + call,
            _ => null,
        };
        if (c6 is null)
        {
            return null;
        }

        c6 = c6.PadRight(6);
        int i0 = AlphaNumSpace.IndexOf(c6[0]), i1 = AlphaNum.IndexOf(c6[1]), i2 = Numeric.IndexOf(c6[2]);
        int i3 = LettersSpace.IndexOf(c6[3]), i4 = LettersSpace.IndexOf(c6[4]), i5 = LettersSpace.IndexOf(c6[5]);
        if (i0 < 0 || i1 < 0 || i2 < 0 || i3 < 0 || i4 < 0 || i5 < 0)
        {
            return null;
        }

        return (uint)((((((((((i0 * 36) + i1) * 10) + i2) * 27) + i3) * 27) + i4) * 27) + i5);
    }

    /// <summary>A grid ("FN42"), report ("-12"), "RRR", "RR73", "73" or nothing, as g15.</summary>
    private static int? PackGrid(string s)
    {
        switch (s)
        {
            case "":
                return MaxGrid4 + 1;
            case "RRR":
                return MaxGrid4 + 2;
            case "RR73":
                return MaxGrid4 + 3;
            case "73":
                return MaxGrid4 + 4;
        }

        if (s.Length == 4 && s[0] is >= 'A' and <= 'R' && s[1] is >= 'A' and <= 'R' && char.IsAsciiDigit(s[2]) && char.IsAsciiDigit(s[3]) && s != "RR73")
        {
            return ((((((s[0] - 'A') * 18) + (s[1] - 'A')) * 10) + (s[2] - '0')) * 10) + (s[3] - '0');
        }

        if ((s.StartsWith('+') || s.StartsWith('-')) && int.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var dd)
            && dd is >= -30 and <= 99)
        {
            return MaxGrid4 + 35 + dd;
        }

        return null;
    }

    /// <summary>The text of a 77-bit message; null for a type not handled or a field that does not unpack.</summary>
    public static string? Unpack(bool[] bits, CallsignHashes? hashes = null)
    {
        var r = new BitReader(bits);
        var i3 = (int)new BitReader(bits, 74).Get(3);
        var n3 = (int)new BitReader(bits, 71).Get(3);
        switch (i3)
        {
            case 1 or 2:
                {
                    var n1 = r.Get(28);
                    var ip1 = r.Get(1);
                    var n2 = r.Get(28);
                    var ip2 = r.Get(1);
                    var ir = r.Get(1) == 1;
                    var g15 = (int)r.Get(15);
                    var c1 = Unpack28((uint)n1, ip1 == 1, i3, hashes);
                    var c2 = Unpack28((uint)n2, ip2 == 1, i3, hashes);
                    var extra = UnpackGrid(g15, ir);
                    return c1 is null || c2 is null || extra is null ? null : Join(c1, c2, extra);
                }

            case 4:
                {
                    var h12 = (uint)r.Get(12);
                    var c58 = r.Get(58);
                    var h1 = r.Get(1) == 1;
                    var r2 = (int)r.Get(2);
                    var cq = r.Get(1) == 1;
                    var chars = new char[11];
                    for (var i = 10; i >= 0; i--)
                    {
                        chars[i] = AlphaNumSpaceSlash[(int)(c58 % 38)];
                        c58 /= 38;
                    }

                    var call = new string(chars).Trim();
                    hashes?.Save(call);
                    var hashed = hashes?.Lookup12(h12) ?? "<...>";
                    if (cq)
                    {
                        return $"CQ {call}";
                    }

                    var (first, second) = h1 ? (call, hashed) : (hashed, call);
                    var extra = r2 switch { 1 => "RRR", 2 => "RR73", 3 => "73", _ => "" };
                    return Join(first, second, extra);
                }

            case 0 when n3 == 0:
                {
                    var value = r.GetBig(71);
                    var chars = new char[13];
                    for (var i = 12; i >= 0; i--)
                    {
                        chars[i] = FreeText[(int)(value % 42)];
                        value /= 42;
                    }

                    var text = new string(chars).Trim();
                    return text.Length == 0 ? null : text;
                }

            case 0 when n3 == 5:
                {
                    var value = r.GetBig(71);
                    return "Telemetry " + value.ToString("X", System.Globalization.CultureInfo.InvariantCulture).TrimStart('0').PadLeft(1, '0');
                }

            default:
                return null;
        }
    }

    /// <summary>The message type, for messages <see cref="Unpack"/> does not handle.</summary>
    public static string TypeOf(bool[] bits)
    {
        var i3 = new BitReader(bits, 74).Get(3);
        var n3 = new BitReader(bits, 71).Get(3);
        return i3 == 0 ? $"type {i3}.{n3}" : $"type {i3}";
    }

    private static string Join(string a, string b, string extra) => extra.Length == 0 ? $"{a} {b}" : $"{a} {b} {extra}";

    private static string? Unpack28(uint n28, bool ip, int i3, CallsignHashes? hashes)
    {
        if (n28 < NTokens)
        {
            if (n28 == 0)
            {
                return "DE";
            }

            if (n28 == 1)
            {
                return "QRZ";
            }

            if (n28 == 2)
            {
                return "CQ";
            }

            if (n28 <= 1002)
            {
                return $"CQ {n28 - 3:000}";
            }

            if (n28 <= 532443)
            {
                var n = n28 - 1003;
                var a = new char[4];
                for (var i = 3; i >= 0; i--)
                {
                    a[i] = LettersSpace[(int)(n % 27)];
                    n /= 27;
                }

                return "CQ " + new string(a).Trim();
            }

            return null;
        }

        n28 -= NTokens;
        if (n28 < Max22)
        {
            return hashes?.Lookup22(n28) ?? "<...>";
        }

        var m = n28 - Max22;
        var c = new char[6];
        c[5] = LettersSpace[(int)(m % 27)];
        m /= 27;
        c[4] = LettersSpace[(int)(m % 27)];
        m /= 27;
        c[3] = LettersSpace[(int)(m % 27)];
        m /= 27;
        c[2] = Numeric[(int)(m % 10)];
        m /= 10;
        c[1] = AlphaNum[(int)(m % 36)];
        m /= 36;
        if (m >= 37)
        {
            return null;
        }

        c[0] = AlphaNumSpace[(int)m];
        var raw = new string(c);
        string call;
        if (raw.StartsWith("3D0", StringComparison.Ordinal) && raw[3] != ' ')
        {
            call = "3DA0" + raw[3..].Trim();
        }
        else if (raw[0] == 'Q' && char.IsAsciiLetter(raw[1]))
        {
            call = "3X" + raw[1..].Trim();
        }
        else
        {
            call = raw.Trim();
        }

        if (call.Length < 3 || call.Contains(' '))
        {
            return null;
        }

        if (ip)
        {
            call += i3 == 1 ? "/R" : "/P";
        }

        hashes?.Save(call);
        return call;
    }

    private static string? UnpackGrid(int g15, bool ir)
    {
        if (g15 < MaxGrid4)
        {
            var d3 = g15 % 10;
            var n = g15 / 10;
            var d2 = n % 10;
            n /= 10;
            var l1 = n % 18;
            var l0 = n / 18;
            if (l0 >= 18)
            {
                return null;
            }

            var grid = $"{(char)('A' + l0)}{(char)('A' + l1)}{d2}{d3}";
            return ir ? "R " + grid : grid;
        }

        var irpt = g15 - MaxGrid4;
        switch (irpt)
        {
            case 1:
                return "";
            case 2:
                return "RRR";
            case 3:
                return "RR73";
            case 4:
                return "73";
        }

        var dd = irpt - 35;
        var report = (dd >= 0 ? "+" : "-") + Math.Abs(dd).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        return ir ? "R" + report : report;
    }

    private sealed class BitWriter
    {
        private readonly List<bool> _bits = [];

        public void Put(BigInteger value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                _bits.Add(!((value >> i) & 1).IsZero);
            }
        }

        public void Put(uint value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                _bits.Add(((value >> i) & 1) != 0);
            }
        }

        public bool[] ToArray() => [.. _bits];
    }

    private sealed class BitReader(bool[] bits, int at = 0)
    {
        private int _at = at;

        public ulong Get(int count)
        {
            ulong v = 0;
            for (var i = 0; i < count; i++)
            {
                v = (v << 1) | (bits[_at++] ? 1UL : 0);
            }

            return v;
        }

        public BigInteger GetBig(int count)
        {
            var v = BigInteger.Zero;
            for (var i = 0; i < count; i++)
            {
                v = (v << 1) | (bits[_at++] ? 1 : 0);
            }

            return v;
        }
    }
}

/// <summary>
/// Callsigns heard, by their 22, 12 and 10-bit hashes: messages with a non-standard callsign
/// carry only the hash of the other station's call, which is shown when it has been heard whole.
/// </summary>
public sealed class CallsignHashes
{
    private const string Chars = " 0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ/";
    private const int MaxEntries = 5000;

    private readonly Dictionary<uint, string> _by22 = [];
    private readonly Lock _lock = new();

    public static uint? Hash22(string call)
    {
        if (call.Length > 11)
        {
            return null;
        }

        ulong n58 = 0;
        foreach (var c in call.PadRight(11))
        {
            var j = Chars.IndexOf(c);
            if (j < 0)
            {
                return null;
            }

            n58 = (38 * n58) + (ulong)j;
        }

        return (uint)((47055833459UL * n58) >> (64 - 22)) & 0x3FFFFF;
    }

    public void Save(string call)
    {
        if (call.StartsWith('<') || Hash22(call) is not { } h)
        {
            return;
        }

        lock (_lock)
        {
            if (_by22.Count >= MaxEntries)
            {
                _by22.Clear();
            }

            _by22[h] = call;
        }
    }

    public string? Lookup22(uint h22)
    {
        lock (_lock)
        {
            return _by22.TryGetValue(h22, out var call) ? $"<{call}>" : null;
        }
    }

    public string? Lookup12(uint h12)
    {
        lock (_lock)
        {
            return _by22.FirstOrDefault(kv => (kv.Key >> 10) == h12).Value is { } call ? $"<{call}>" : null;
        }
    }
}
