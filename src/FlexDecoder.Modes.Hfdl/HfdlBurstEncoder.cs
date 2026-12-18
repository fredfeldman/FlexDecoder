using System.Numerics;
using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Hfdl;

/// <summary>
/// Builds HFDL bursts — the inverse of <see cref="HfdlBurstDecoder"/> — for tests and for
/// measuring the decoder: octets → rate-1/2 code → repetition → interleaver → Gray-mapped,
/// scrambled PSK, after the prekey and preamble, with a probe after every 30 data symbols,
/// shaped by the RRC filter (β = 0.31).
/// </summary>
public static class HfdlBurstEncoder
{
    /// <summary>A burst's symbols (unit amplitude) at 1800 baud.</summary>
    public static Complex[] Symbols(ReadOnlySpan<byte> octets, HfdlMode mode)
    {
        var symbols = new List<Complex>(HfdlPhy.PrekeySymbols + HfdlPhy.PreambleSymbols + (mode.Frames * HfdlPhy.SymbolsPerFrame));
        void Bpsk(IEnumerable<byte> bits) => symbols.AddRange(bits.Select(b => new Complex(HfdlPhy.Bpsk(b), 0)));

        Bpsk(Enumerable.Repeat((byte)1, HfdlPhy.PrekeySymbols)); // 180°
        Bpsk(HfdlPhy.A);
        Bpsk(HfdlPhy.A);
        var shift = HfdlPhy.ShiftOf(mode);
        Bpsk(Enumerable.Range(0, HfdlPhy.SequenceLength).Select(j => HfdlPhy.MShifted(shift, j)));
        Bpsk(Enumerable.Range(0, HfdlPhy.M2Length).Select(j => HfdlPhy.MShifted(shift, j)));
        for (var i = 0; i < HfdlPhy.TRepeats; i++)
        {
            Bpsk(HfdlPhy.T);
        }

        var bits = HfdlCoding.ToBits(octets);
        Array.Resize(ref bits, mode.EncoderBits);
        var data = DataSymbols(bits, mode);
        for (var f = 0; f < mode.Frames; f++)
        {
            symbols.AddRange(data.AsSpan(f * HfdlPhy.DataSymbolsPerFrame, HfdlPhy.DataSymbolsPerFrame).ToArray());
            Bpsk(HfdlPhy.T);
        }

        return [.. symbols];
    }

    /// <summary>
    /// The data symbols (all frames, without probes) that carry <paramref name="bits"/>
    /// (<see cref="HfdlMode.EncoderBits"/> of them): coded, repeated, interleaved, Gray-mapped, scrambled.
    /// </summary>
    internal static Complex[] DataSymbols(ReadOnlySpan<byte> bits, HfdlMode mode)
    {
        var coded = ConvolutionalCode.Encode(bits);
        var repeated = coded.SelectMany(c => Enumerable.Repeat(c, mode.Repetition)).ToArray();
        var chips = HfdlCoding.Interleave(repeated, mode);

        var points = 1 << mode.BitsPerSymbol;
        var phaseOfLabel = new int[points];
        for (var i = 0; i < points; i++)
        {
            phaseOfLabel[HfdlPhy.LabelOfPhase(i)] = i;
        }

        var symbols = new Complex[mode.Frames * HfdlPhy.DataSymbolsPerFrame];
        var chip = 0;
        for (var dataIndex = 0; dataIndex < symbols.Length; dataIndex++)
        {
            var label = 0;
            for (var b = 0; b < mode.BitsPerSymbol; b++)
            {
                label = (label << 1) | chips[chip++];
            }

            var phase = (phaseOfLabel[label] + (HfdlPhy.Scrambler[dataIndex % HfdlPhy.Scrambler.Length] * points / 2)) % points;
            symbols[dataIndex] = Complex.FromPolarCoordinates(1, 2 * Math.PI * phase / points);
        }

        return symbols;
    }

    /// <summary>
    /// A burst as interleaved complex baseband at 12 kHz (the channel extractor's rate), the
    /// M-PSK carrier at 0 Hz. Mean power over the burst is about 1/4·(RRC gain); measure it
    /// rather than assume it.
    /// </summary>
    public static float[] Modulate(ReadOnlySpan<byte> octets, HfdlMode mode)
    {
        const int sps = 4;
        var symbols = Symbols(octets, mode);
        var rrc = FirDesign.RootRaisedCosine(sps, HfdlPhy.RollOff, 8);
        var impulses = new float[((symbols.Length * sps) + rrc.Length) * 2];
        for (var s = 0; s < symbols.Length; s++)
        {
            impulses[2 * (s * sps)] = (float)symbols[s].Real;
            impulses[(2 * (s * sps)) + 1] = (float)symbols[s].Imaginary;
        }

        var shaped = new float[impulses.Length];
        new ComplexFirDecimator(rrc, 1).Process(impulses, shaped);
        return new RationalResampler(5, 3, HfdlPhy.SymbolRate * sps, 1_500).Process(shaped); // 7.2 → 12 kHz
    }

    /// <summary>
    /// A 64-octet squitter-shaped frame (octet 0 bit 0 clear, CRC after it), random content,
    /// padded with zero octets to fill a burst of <paramref name="mode"/>. Its CRC covers 64
    /// octets in every mode, so decode rates of different modes compare like with like.
    /// </summary>
    public static byte[] TestFrame(HfdlMode mode, Random random)
    {
        var body = new byte[HfdlFrame.SpduLength];
        random.NextBytes(body);
        body[0] &= 0xFE;
        var crc = HfdlCoding.Crc16(body);
        var octets = new byte[mode.EncoderBits / 8];
        body.CopyTo(octets, 0);
        octets[HfdlFrame.SpduLength] = (byte)crc;
        octets[HfdlFrame.SpduLength + 1] = (byte)(crc >> 8);
        return octets;
    }
}
