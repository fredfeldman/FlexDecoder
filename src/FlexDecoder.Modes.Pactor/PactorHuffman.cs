namespace FlexDecoder.Modes.Pactor;

/// <summary>
/// PACTOR-I's fixed Huffman code for 7-bit ASCII: 2 to 15 bits a character, the first bit of
/// each code string below sent first on air.
/// </summary>
/// <remarks>
/// Source: ARRL, "PACTOR" technical description by Steven L. Karty, N5SK, section 9 "PACTOR
/// Huffman compression" (https://www.arrl.org/pactor), "LSB [sent first] on left". Two slips in
/// that table are corrected here: 'n' is listed with ASCII value 10 (it is 110), and '[' and ']'
/// are both given 001010001101000. The 128 published codes, with the duplicate removed, leave
/// exactly one free 15-bit leaf (001010001101001); it is given to ']' since the table otherwise
/// assigns codes in the order it lists the characters, '[' first. That one assignment is an
/// inference, not a published fact. With it the code is complete (Kraft sum exactly 1).
/// </remarks>
public static class PactorHuffman
{
    /// <summary>Code for each ASCII value 0–127, bits in transmission order.</summary>
    public static readonly IReadOnlyList<string> Codes =
    [
        "111100111000110", "111100111000101", "111100111000100", "111100111000011", "111100111000010", "111100111000001", "111100111000000", "111100001111111", // 0-7
        "111100001111110", "111100001111101", "001101", "111100001111100", "111100001111011", "001100", "111100001111010", "111100001111001", // 8-15
        "111100001110111", "111100001110110", "111100001110101", "111100001110100", "111100001110011", "111100001110010", "111100001110001", "111100001110000", // 16-23
        "111100001101111", "111100001101110", "111100111000111", "111100001101101", "1100011001", "111100001101100", "111100001111000", "110001101111111", // 24-31
        "10", "11110011101", "110001101100", "0010100011011", "0001010111001", "110001101101", "111100111001", "110001101110", // 32-39
        "110011011", "110011100", "001010001100", "111100111110", "1100101", "00010101111", "1100100", "11110011110", // 40-47
        "11000111", "001010000", "0001011010", "0001011011", "0001011100", "0001010101", "0001011101", "0001011110", // 48-55
        "0001011111", "0001010010", "00101000111", "11110000110100", "0001010111010", "1111000010", "111100111111", "1100110101", // 56-63
        "0001010111000", "00101001", "11001111", "11110001", "0001101", "11000000", "11001100", "00010100111", // 64-71
        "0010100010", "11110010", "1100000110", "1100110100", "110011101", "111101010", "111100000", "000101000", // 72-79
        "000101100", "1111010111", "110000010", "1111011", "11110100", "1100000111", "1100011000", "0001010100", // 80-87
        "0001010111011", "00101000110101", "111100110", "001010001101000", "11110000110101", "001010001101001", "110001101111110", "111100001100", // 88-95
        "110001101111101", "01000", "0000110", "010011", "00111", "011", "0000111", "000111", // 96-103
        "000100", "1101", "00010100110", "0010101", "000010", "001011", "0101", "010010", // 104-111
        "11000010", "1111010110", "1110", "00100", "00000", "11111", "11000011", "0001100", // 112-119
        "1100011010", "0001010110", "1100010", "110001101111100", "110001101111011", "110001101111010", "110001101111001", "110001101111000", // 120-127
    ];

    /// <summary>ASCII RS, sent as the idle character when there is nothing to send.</summary>
    public const byte Idle = 0x1E;

    private static readonly Node Root = Build();

    /// <summary>Bits of <paramref name="ascii"/> (0–127), in transmission order.</summary>
    public static string Encode(byte ascii) => Codes[ascii & 0x7F];

    /// <summary>
    /// Decodes characters from <paramref name="bits"/> (transmission order) until the bits run
    /// out; a code cut off at the end is dropped (characters are never split across packets).
    /// </summary>
    public static List<byte> Decode(ReadOnlySpan<bool> bits)
    {
        var result = new List<byte>();
        var node = Root;
        foreach (var bit in bits)
        {
            node = bit ? node.One! : node.Zero!;
            if (node.Value >= 0)
            {
                result.Add((byte)node.Value);
                node = Root;
            }
        }

        return result;
    }

    private static Node Build()
    {
        var root = new Node();
        for (var c = 0; c < Codes.Count; c++)
        {
            var node = root;
            foreach (var bit in Codes[c])
            {
                node = bit == '1' ? node.One ??= new Node() : node.Zero ??= new Node();
            }

            node.Value = c;
        }

        return root;
    }

    private sealed class Node
    {
        public Node? Zero;
        public Node? One;
        public int Value = -1;
    }
}
