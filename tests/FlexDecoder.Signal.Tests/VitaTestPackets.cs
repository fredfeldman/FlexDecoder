using System.Buffers.Binary;

namespace FlexDecoder.Signal.Tests;

/// <summary>Builds VITA-49 packets for tests, following the standard's header layout.</summary>
internal static class VitaTestPackets
{
    public static byte[] Build(
        int type,
        byte[] payload,
        uint? streamId = null,
        uint? classIdHigh = null,
        uint? classIdLow = null,
        uint? integerTimestamp = null,
        ulong? fractionalTimestamp = null,
        uint? trailer = null,
        int packetCount = 0)
    {
        if (payload.Length % 4 != 0)
        {
            payload = [.. payload, .. new byte[4 - (payload.Length % 4)]];
        }

        var words = new List<uint>();
        if (streamId is { } sid) words.Add(sid);
        if (classIdHigh is { } ch) { words.Add(ch); words.Add(classIdLow!.Value); }
        if (integerTimestamp is { } its) words.Add(its);
        if (fractionalTimestamp is { } fts) { words.Add((uint)(fts >> 32)); words.Add((uint)fts); }

        var sizeWords = 1 + words.Count + (payload.Length / 4) + (trailer is null ? 0 : 1);
        uint header = ((uint)type << 28)
            | (classIdHigh is null ? 0 : 1u << 27)
            | (trailer is null ? 0 : 1u << 26)
            | (integerTimestamp is null ? 0 : 1u << 22)
            | (fractionalTimestamp is null ? 0 : 1u << 20)
            | ((uint)(packetCount & 0xF) << 16)
            | (uint)sizeWords;

        var bytes = new byte[sizeWords * 4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, header);
        var offset = 4;
        foreach (var w in words)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), w);
            offset += 4;
        }

        payload.CopyTo(bytes, offset);
        offset += payload.Length;
        if (trailer is { } t)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), t);
        }

        return bytes;
    }

    public static byte[] Floats(IEnumerable<float> values, bool bigEndian)
    {
        var list = values.ToList();
        var bytes = new byte[list.Count * 4];
        for (var i = 0; i < list.Count; i++)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(i * 4), list[i]);
            }
            else
            {
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), list[i]);
            }
        }

        return bytes;
    }

    /// <summary>A complex tone as interleaved I/Q.</summary>
    public static float[] Tone(int pairs, double cyclesPerSample, float amplitude = 0.5f)
    {
        var s = new float[pairs * 2];
        for (var n = 0; n < pairs; n++)
        {
            var ph = 2 * Math.PI * cyclesPerSample * n;
            s[2 * n] = (float)(amplitude * Math.Cos(ph));
            s[(2 * n) + 1] = (float)(amplitude * Math.Sin(ph));
        }

        return s;
    }
}
