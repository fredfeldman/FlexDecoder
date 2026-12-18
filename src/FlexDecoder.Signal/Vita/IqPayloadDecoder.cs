using System.Buffers.Binary;

namespace FlexDecoder.Signal.Vita;

public enum FloatByteOrder
{
    Unknown,
    BigEndian,
    LittleEndian,
}

/// <summary>
/// Decodes an I/Q payload of 32-bit floats. FlexRadio does not document the byte order of
/// DAX IQ samples, so the first payloads are checked both ways and the order that gives
/// plausible values (finite, not absurdly large, no denormal-sized values) is locked in.
/// </summary>
public sealed class IqPayloadDecoder
{
    // Loose on purpose: FlexRadio sends int16-scale values (up to ±32768) as floats.
    private const float PlausibleLimit = 1e6f;
    private int _bigVotes;
    private int _littleVotes;

    public FloatByteOrder ByteOrder { get; private set; }

    /// <summary>Fixes the byte order when the source reports it, ending detection.</summary>
    public void SetByteOrder(FloatByteOrder byteOrder) => ByteOrder = byteOrder;

    /// <summary>The first <paramref name="count"/> floats read with the given order, for diagnostics.</summary>
    public static float[] Peek(ReadOnlySpan<byte> payload, bool bigEndian, int count)
    {
        var n = Math.Min(count, payload.Length / 4);
        var values = new float[n];
        for (var i = 0; i < n; i++)
        {
            var bytes = payload.Slice(i * 4, 4);
            values[i] = bigEndian ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadSingleLittleEndian(bytes);
        }

        return values;
    }

    /// <summary>Creates a decoder; pass a known order to skip detection.</summary>
    public IqPayloadDecoder(FloatByteOrder byteOrder = FloatByteOrder.Unknown) => ByteOrder = byteOrder;

    /// <summary>
    /// Decodes interleaved I/Q floats. Returns null while the byte order is still being
    /// detected or when the payload cannot be float I/Q (length not a multiple of 8).
    /// </summary>
    public float[]? Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0 || payload.Length % 8 != 0)
        {
            return null;
        }

        if (ByteOrder == FloatByteOrder.Unknown)
        {
            var bigOk = IsPlausible(payload, bigEndian: true);
            var littleOk = IsPlausible(payload, bigEndian: false);
            if (bigOk && !littleOk)
            {
                _bigVotes++;
            }
            else if (littleOk && !bigOk)
            {
                _littleVotes++;
            }

            // Silence (all zeros) is plausible both ways and casts no vote.
            if (_bigVotes >= 3)
            {
                ByteOrder = FloatByteOrder.BigEndian;
            }
            else if (_littleVotes >= 3)
            {
                ByteOrder = FloatByteOrder.LittleEndian;
            }
            else
            {
                return null;
            }
        }

        var samples = new float[payload.Length / 4];
        var big = ByteOrder == FloatByteOrder.BigEndian;
        for (var i = 0; i < samples.Length; i++)
        {
            var bytes = payload.Slice(i * 4, 4);
            samples[i] = big ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadSingleLittleEndian(bytes);
        }

        return samples;
    }

    private static bool IsPlausible(ReadOnlySpan<byte> payload, bool bigEndian)
    {
        var anyNonZero = false;
        for (var i = 0; i + 4 <= payload.Length; i += 4)
        {
            var bytes = payload.Slice(i, 4);
            var v = bigEndian ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadSingleLittleEndian(bytes);
            if (!float.IsFinite(v) || Math.Abs(v) > PlausibleLimit)
            {
                return false;
            }

            // Tiny denormal-like values are what the wrong byte order typically produces.
            if (v != 0 && Math.Abs(v) < 1e-30f)
            {
                return false;
            }

            anyNonZero |= v != 0;
        }

        return anyNonZero;
    }
}
