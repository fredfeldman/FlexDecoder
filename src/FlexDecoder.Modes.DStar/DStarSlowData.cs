using System.Text;

namespace FlexDecoder.Modes.DStar;

/// <summary>
/// Slow data: the 24 data bits of each voice frame, descrambled (XOR 0x70 0x4F 0x93), paired into
/// 6-byte blocks after each sync frame (frames 1 and 2, 3 and 4 … 19 and 20). The first byte of a
/// block says what the other five hold: 0x3n GPS text (n bytes), 0x4n the n-th five characters of
/// the 20-character message, 0x5n the radio header again (n bytes), 0x66 filler. Fast data (0x8n,
/// 0x9n) and squelch codes (0xCn) are not read. The specification's own type table did not survive
/// in the copy read; these are the types in common use (assumed).
/// </summary>
public sealed class DStarSlowData
{
    private readonly byte[] _block = new byte[6];
    private bool _half;
    /// <summary>For each of the 20 message characters, how often each value was received: repeats are voted.</summary>
    private readonly Dictionary<char, int>[] _votes = [.. Enumerable.Range(0, 20).Select(_ => new Dictionary<char, int>())];
    private readonly StringBuilder _gps = new();
    private readonly List<string> _gpsLines = [];
    private readonly List<byte> _header = [];

    /// <summary>The message so far (missing characters as spaces); null when none was received.</summary>
    public string? Message => _votes.Any(v => v.Count > 0)
        ? new string([.. _votes.Select(v => v.Count == 0 ? ' ' : v.MaxBy(kv => kv.Value).Key)]).TrimEnd()
        : null;

    /// <summary>The message is whole: all four blocks received.</summary>
    public bool MessageComplete => _votes.All(v => v.Count > 0);

    /// <summary>GPS lines received whole (NMEA sentences, D-PRS lines).</summary>
    public IReadOnlyList<string> GpsLines => _gpsLines;

    /// <summary>The radio header repeated in slow data, when 41 bytes with a good CRC were received.</summary>
    public DStarHeader? Header { get; private set; }

    /// <summary>A sync frame: the next data frame starts a block.</summary>
    public void Sync() => _half = false;

    /// <summary>Adds one data frame's three bytes, still scrambled.</summary>
    public void Add(ReadOnlySpan<byte> scrambled)
    {
        var offset = _half ? 3 : 0;
        for (var i = 0; i < 3; i++)
        {
            _block[offset + i] = (byte)(scrambled[i] ^ DStar.DataScramble[i]);
        }

        if (!_half)
        {
            _half = true;
            return;
        }

        _half = false;
        Block();
    }

    private void Block()
    {
        var type = _block[0] >> 4;
        var n = _block[0] & 0x0F;
        switch (type)
        {
            case 0x3 when n is >= 1 and <= 5:
                for (var i = 1; i <= n; i++)
                {
                    Gps((char)_block[i]);
                }

                break;
            case 0x4 when n <= 3:
                for (var i = 0; i < 5; i++)
                {
                    var b = _block[1 + i];
                    var c = b is >= 0x20 and < 0x7F ? (char)b : ' ';
                    var votes = _votes[(5 * n) + i];
                    votes[c] = votes.GetValueOrDefault(c) + 1;
                }

                break;
            case 0x5 when n is >= 1 and <= 5:
                for (var i = 1; i <= n; i++)
                {
                    _header.Add(_block[i]);
                }

                if (_header.Count >= DStar.HeaderBytes)
                {
                    var last = _header.GetRange(_header.Count - DStar.HeaderBytes, DStar.HeaderBytes).ToArray();
                    if (DStarHeader.Parse(last) is { } header)
                    {
                        Header ??= header;
                        _header.Clear();
                    }
                    else if (_header.Count > 2 * DStar.HeaderBytes)
                    {
                        _header.RemoveRange(0, _header.Count - DStar.HeaderBytes);
                    }
                }

                break;
        }
    }

    private void Gps(char c)
    {
        if (c is '\r' or '\n')
        {
            Line();
            return;
        }

        // A new sentence starts at '$' (D-PRS lines start "$$CRC").
        if (c == '$' && _gps.Length > 0 && !(_gps.Length == 1 && _gps[0] == '$'))
        {
            Line();
        }

        if (c is >= ' ' and < (char)0x7F)
        {
            _gps.Append(c);
        }

        if (_gps.Length > 200)
        {
            _gps.Clear();
        }
    }

    private void Line()
    {
        var line = _gps.ToString().Trim();
        _gps.Clear();
        if (line.Length >= 6 && !_gpsLines.Contains(line))
        {
            _gpsLines.Add(line);
        }
    }

    /// <summary>A transmission ended: a GPS line still being received is kept if it looks whole.</summary>
    public void End()
    {
        // A line cut off by the end is kept when it looks whole and is not the start of one already received.
        var line = _gps.ToString().Trim();
        if ((line.Contains('*') || line.StartsWith("$$CRC", StringComparison.Ordinal)) && !_gpsLines.Any(l => l.StartsWith(line, StringComparison.Ordinal)))
        {
            Line();
        }
    }
}
