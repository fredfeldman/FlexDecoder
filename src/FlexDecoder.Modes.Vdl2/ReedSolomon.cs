using FlexDecoder.Dsp;

namespace FlexDecoder.Modes.Vdl2;

/// <summary>
/// The VDL Mode 2 outer code: RS(255,249) over GF(256), field polynomial 0x187, first
/// consecutive root α^120, primitive element α. A codeword is 255 symbols, highest degree
/// first: 249 data then 6 parity. Decodes errors and erasures (2·errors + erasures ≤ 6).
/// </summary>
internal static class ReedSolomon
{
    public const int N = ReedSolomonCode.N;
    public const int K = 249;
    public const int Parity = N - K;

    private static readonly ReedSolomonCode Code = new(0x187, 120, Parity);

    public static byte Mul(byte a, byte b) => Code.Mul(a, b);

    /// <summary>The 6 parity symbols for 249 data symbols.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> data) => Code.Encode(data);

    public static byte[] Syndromes(ReadOnlySpan<byte> codeword) => Code.Syndromes(codeword);

    /// <summary>
    /// Corrects <paramref name="codeword"/> (255 symbols) in place. Returns the number of symbols
    /// changed, or −1 if it cannot be corrected.
    /// </summary>
    /// <param name="erasures">Positions known to be unreliable (set to 0 before decoding).</param>
    public static int Decode(Span<byte> codeword, ReadOnlySpan<int> erasures = default) => Code.Decode(codeword, erasures);
}
