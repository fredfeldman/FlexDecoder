namespace FlexDecoder.Modes.Hfdl;

public enum HfdlFrameKind
{
    /// <summary>Squitter: ground station announcement (slot 0 of each frequency's 32 s frame).</summary>
    Spdu,

    /// <summary>Media access PDU: carries link-layer frames to or from aircraft.</summary>
    Mpdu,
}

/// <summary>The octets of one decoded burst.</summary>
/// <param name="Octets">Everything the burst carried after FEC, including CRC, flush and fill.</param>
/// <param name="CheckedLength">Octets covered by the checked CRC (the SPDU, or the MPDU header).</param>
public sealed record HfdlFrame(HfdlFrameKind Kind, bool? Downlink, byte[] Octets, int CheckedLength, bool CrcOk)
{
    public const int SpduLength = 64;

    /// <summary>
    /// Classifies the octets and checks the CRC that covers the SPDU or the MPDU header
    /// (octet 0 bit 0: 0 = SPDU, 1 = MPDU; MPDU bit 1: 1 = downlink).
    /// </summary>
    public static HfdlFrame From(byte[] octets)
    {
        if (octets.Length == 0)
        {
            return new HfdlFrame(HfdlFrameKind.Mpdu, null, octets, 0, false);
        }

        var b0 = octets[0];
        if ((b0 & 1) == 0)
        {
            return new HfdlFrame(HfdlFrameKind.Spdu, null, octets, SpduLength, HfdlCoding.CrcMatches(octets, SpduLength));
        }

        var downlink = (b0 & 2) != 0;
        int headerLength;
        if (downlink)
        {
            headerLength = 6 + ((b0 >> 2) & 0xF);
        }
        else
        {
            // Uplink: 2 octets, then per aircraft 2 octets plus one per LPDU (count in the high nibble of its second octet).
            var aircraft = ((b0 >> 4) & 7) + 1;
            headerLength = 2;
            for (var i = 0; i < aircraft; i++)
            {
                if (headerLength + 1 >= octets.Length)
                {
                    return new HfdlFrame(HfdlFrameKind.Mpdu, false, octets, 0, false);
                }

                var lpdus = octets[headerLength + 1] >> 4;
                headerLength += 2 + lpdus;
            }
        }

        return new HfdlFrame(HfdlFrameKind.Mpdu, downlink, octets, headerLength, HfdlCoding.CrcMatches(octets, headerLength));
    }

    /// <summary>Why a frame whose CRC passed was still not believed (<see cref="HfdlFrameCheck"/>), or null.</summary>
    public string? Rejected { get; init; }

    /// <summary>CRC passed and the frame is believable.</summary>
    public bool Valid => CrcOk && Rejected is null;

    public override string ToString() =>
        $"{(Kind == HfdlFrameKind.Spdu ? "SPDU" : Downlink == true ? "MPDU down" : "MPDU up")}, CRC {(CrcOk ? "OK" : "bad")}{(Rejected is null ? "" : $", rejected: {Rejected}")}";
}
