namespace FlexDecoder.Dsp;

/// <summary>In-place radix-2 complex FFT on interleaved I/Q floats, with tables built once per size.</summary>
public sealed class Fft
{
    private readonly int[] _bitReverse;
    private readonly float[] _cos;
    private readonly float[] _sin;

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "FFT size must be a power of two, at least 2.");
        }

        Size = size;
        var bits = (int)Math.Log2(size);
        _bitReverse = new int[size];
        for (var i = 0; i < size; i++)
        {
            var r = 0;
            for (var b = 0; b < bits; b++)
            {
                r |= ((i >> b) & 1) << (bits - 1 - b);
            }

            _bitReverse[i] = r;
        }

        _cos = new float[size / 2];
        _sin = new float[size / 2];
        for (var i = 0; i < size / 2; i++)
        {
            var angle = -2 * Math.PI * i / size;
            _cos[i] = (float)Math.Cos(angle);
            _sin[i] = (float)Math.Sin(angle);
        }
    }

    public int Size { get; }

    /// <summary>Forward transform of <see cref="Size"/> complex values (2 × Size floats), in place.</summary>
    public void Forward(Span<float> data)
    {
        if (data.Length < Size * 2)
        {
            throw new ArgumentException($"Need {Size * 2} floats, got {data.Length}.", nameof(data));
        }

        for (var i = 0; i < Size; i++)
        {
            var j = _bitReverse[i];
            if (j > i)
            {
                (data[2 * i], data[2 * j]) = (data[2 * j], data[2 * i]);
                (data[(2 * i) + 1], data[(2 * j) + 1]) = (data[(2 * j) + 1], data[(2 * i) + 1]);
            }
        }

        for (var length = 2; length <= Size; length <<= 1)
        {
            var half = length / 2;
            var step = Size / length;
            for (var start = 0; start < Size; start += length)
            {
                for (var k = 0; k < half; k++)
                {
                    var wr = _cos[k * step];
                    var wi = _sin[k * step];
                    var a = 2 * (start + k);
                    var b = 2 * (start + k + half);
                    var br = (data[b] * wr) - (data[b + 1] * wi);
                    var bi = (data[b] * wi) + (data[b + 1] * wr);
                    data[b] = data[a] - br;
                    data[b + 1] = data[a + 1] - bi;
                    data[a] += br;
                    data[a + 1] += bi;
                }
            }
        }
    }

    /// <summary>A Blackman-Harris window (4-term), low sidelobes for spectrum display.</summary>
    public static float[] BlackmanHarris(int size)
    {
        var w = new float[size];
        for (var i = 0; i < size; i++)
        {
            var x = 2 * Math.PI * i / (size - 1);
            w[i] = (float)(0.35875 - (0.48829 * Math.Cos(x)) + (0.14128 * Math.Cos(2 * x)) - (0.01168 * Math.Cos(3 * x)));
        }

        return w;
    }
}
