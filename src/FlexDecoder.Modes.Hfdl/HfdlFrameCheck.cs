namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Checks beyond the frame CRC, so that noise which passes CRC-16 by chance (once in 65 536
/// tries) is not taken for a frame. Real frames always pass them:
/// <list type="bullet">
/// <item>MPDU: its LPDUs fit in the burst, and at least one passes its own CRC, or the burst
/// carries at least four octets of zero fill after the last LPDU.</item>
/// <item>Any frame: the fill after the data is zero. The last octet is left out, because it
/// holds bits after the encoder flush.</item>
/// <item>SPDU, when a ground-station directory is given: the sender and the other stations it
/// lists are known (or 0).</item>
/// </list>
/// </summary>
public static class HfdlFrameCheck
{
    /// <summary>Zero fill octets that make an MPDU believable even if none of its LPDUs checks.</summary>
    public const int MinZeroFillForMpdu = 4;

    /// <summary>Null if the frame is believable, else why not. Call only for a frame whose CRC passed.</summary>
    /// <param name="isKnownGroundStation">Whether a ground-station ID is known; null skips that check.</param>
    public static string? Problem(HfdlFrame frame, Func<int, bool>? isKnownGroundStation = null)
    {
        var octets = frame.Octets;
        if (frame.Kind == HfdlFrameKind.Spdu)
        {
            if (!ZeroFill(octets, HfdlFrame.SpduLength + 2, out _))
            {
                return "fill after the squitter is not zero";
            }

            if (isKnownGroundStation is not null)
            {
                var squitter = HfdlPduParser.ParseSquitter(octets);
                if (!isKnownGroundStation(squitter.GroundStationId))
                {
                    return $"squitter from unknown ground station {squitter.GroundStationId}";
                }

                if (squitter.Stations.FirstOrDefault(s => s.Id != 0 && !isKnownGroundStation(s.Id)) is { } unknown)
                {
                    return $"squitter lists unknown ground station {unknown.Id}";
                }
            }

            return null;
        }

        if (frame.CheckedLength + 2 > octets.Length)
        {
            return "MPDU header does not fit";
        }

        HfdlMpdu mpdu;
        try
        {
            mpdu = HfdlPduParser.ParseMpdu(octets, frame.CheckedLength);
        }
        catch (IndexOutOfRangeException)
        {
            return "MPDU header does not parse";
        }

        if (mpdu.Truncated)
        {
            return "MPDU LPDUs do not fit in the burst";
        }

        var end = frame.CheckedLength + 2 + mpdu.Lpdus.Sum(l => l.Octets.Length);
        if (!ZeroFill(octets, end, out var zeros))
        {
            return "fill after the last LPDU is not zero";
        }

        if (mpdu.Lpdus.Count > 0 && !mpdu.Lpdus.Any(l => l.CrcOk) && zeros < MinZeroFillForMpdu)
        {
            return "no LPDU passed its CRC";
        }

        if (mpdu.Lpdus.Count == 0 && zeros < MinZeroFillForMpdu)
        {
            return "MPDU without LPDUs and too little fill to check";
        }

        return null;
    }

    /// <summary>Whether octets from <paramref name="from"/> to the last-but-one are all zero; <paramref name="count"/> is how many there are.</summary>
    private static bool ZeroFill(byte[] octets, int from, out int count)
    {
        count = Math.Max(0, octets.Length - 1 - from);
        for (var i = from; i < octets.Length - 1; i++)
        {
            if (octets[i] != 0)
            {
                return false;
            }
        }

        return true;
    }
}
