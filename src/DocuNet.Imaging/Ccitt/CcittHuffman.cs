namespace DocuNet.Imaging.Ccitt;

/// <summary>
/// The ITU-T T.4 Modified Huffman run-length code tables (Tables 2 and 3 of T.4), shared by the Group 4 encoder
/// and decoder, plus 13-bit lookup tables for fast decoding.
/// </summary>
/// <remarks>
/// A run is coded as zero or more make-up codes (multiples of 64, at most 2560 each) followed by exactly one
/// terminating code (0..63). White and black runs have separate tables; the extended make-up codes for 1792..2560
/// are common to both colors.
/// </remarks>
internal static class CcittHuffman
{
    /// <summary>The longest code is 13 bits (black make-up codes 512..1728).</summary>
    public const int LookupBits = 13;

    /// <summary>The largest run a single make-up code can express.</summary>
    public const int MaxMakeUp = 2560;

    // Codes as strings of '0'/'1', indexed by run length / 64 - 1 for the make-up tables. Kept as text so they can
    // be compared character by character with the tables printed in ITU-T T.4.
    private static readonly string[] WhiteTerminating =
    [
        "00110101", "000111", "0111", "1000", "1011", "1100", "1110", "1111",
        "10011", "10100", "00111", "01000", "001000", "000011", "110100", "110101",
        "101010", "101011", "0100111", "0001100", "0001000", "0010111", "0000011", "0000100",
        "0101000", "0101011", "0010011", "0100100", "0011000", "00000010", "00000011", "00011010",
        "00011011", "00010010", "00010011", "00010100", "00010101", "00010110", "00010111", "00101000",
        "00101001", "00101010", "00101011", "00101100", "00101101", "00000100", "00000101", "00001010",
        "00001011", "01010010", "01010011", "01010100", "01010101", "00100100", "00100101", "01011000",
        "01011001", "01011010", "01011011", "01001010", "01001011", "00110010", "00110011", "00110100",
    ];

    private static readonly string[] WhiteMakeUp =
    [
        "11011", "10010", "010111", "0110111", "00110110", "00110111", "01100100", "01100101", // 64..512
        "01101000", "01100111", "011001100", "011001101", "011010010", "011010011", "011010100", "011010101", // 576..1024
        "011010110", "011010111", "011011000", "011011001", "011011010", "011011011", "010011000", "010011001", // 1088..1536
        "010011010", "011000", "010011011", // 1600..1728
    ];

    private static readonly string[] BlackTerminating =
    [
        "0000110111", "010", "11", "10", "011", "0011", "0010", "00011",
        "000101", "000100", "0000100", "0000101", "0000111", "00000100", "00000111", "000011000",
        "0000010111", "0000011000", "0000001000", "00001100111", "00001101000", "00001101100", "00000110111", "00000101000",
        "00000010111", "00000011000", "000011001010", "000011001011", "000011001100", "000011001101", "000001101000", "000001101001",
        "000001101010", "000001101011", "000011010010", "000011010011", "000011010100", "000011010101", "000011010110", "000011010111",
        "000001101100", "000001101101", "000011011010", "000011011011", "000001010100", "000001010101", "000001010110", "000001010111",
        "000001100100", "000001100101", "000001010010", "000001010011", "000000100100", "000000110111", "000000111000", "000000100111",
        "000000101000", "000001011000", "000001011001", "000000101011", "000000101100", "000001011010", "000001100110", "000001100111",
    ];

    private static readonly string[] BlackMakeUp =
    [
        "0000001111", "000011001000", "000011001001", "000001011011", "000000110011", "000000110100", "000000110101", "0000001101100", // 64..512
        "0000001101101", "0000001001010", "0000001001011", "0000001001100", "0000001001101", "0000001110010", "0000001110011", "0000001110100", // 576..1024
        "0000001110101", "0000001110110", "0000001110111", "0000001010010", "0000001010011", "0000001010100", "0000001010101", "0000001011010", // 1088..1536
        "0000001011011", "0000001100100", "0000001100101", // 1600..1728
    ];

    /// <summary>Extended make-up codes for 1792..2560, shared by both colors.</summary>
    private static readonly string[] ExtendedMakeUp =
    [
        "00000001000", "00000001100", "00000001101", "000000010010", "000000010011", "000000010100", "000000010101",
        "000000010110", "000000010111", "000000011100", "000000011101", "000000011110", "000000011111",
    ];

    /// <summary>Encoder table: code bits and length for white runs 0..63 and make-up runs 64..2560 (index run / 64 + 63).</summary>
    public static readonly Code[] WhiteCodes = BuildCodeTable(WhiteTerminating, WhiteMakeUp);

    /// <summary>Encoder table for black runs, laid out like <see cref="WhiteCodes"/>.</summary>
    public static readonly Code[] BlackCodes = BuildCodeTable(BlackTerminating, BlackMakeUp);

    /// <summary>
    /// Decoder table for white runs, indexed by the next <see cref="LookupBits"/> bits:
    /// <c>(codeLength &lt;&lt; 16) | runLength</c>, or 0 for a bit pattern that starts no valid code.
    /// </summary>
    public static readonly int[] WhiteLookup = BuildLookup(WhiteCodes);

    /// <summary>Decoder table for black runs, laid out like <see cref="WhiteLookup"/>.</summary>
    public static readonly int[] BlackLookup = BuildLookup(BlackCodes);

    /// <summary>Encoder index of a run: terminating runs map to themselves, make-up runs (multiples of 64) to 63 + run / 64.</summary>
    public static int IndexOf(int run) => run < 64 ? run : 63 + (run / 64);

    /// <summary>The run length encoded at encoder index <paramref name="index"/>.</summary>
    private static int RunAt(int index) => index < 64 ? index : (index - 63) * 64;

    private static Code[] BuildCodeTable(string[] terminating, string[] makeUp)
    {
        var table = new Code[64 + (MaxMakeUp / 64)];
        for (int i = 0; i < 64; i++)
        {
            table[i] = Parse(terminating[i]);
        }

        for (int i = 0; i < makeUp.Length; i++)
        {
            table[64 + i] = Parse(makeUp[i]);
        }

        for (int i = 0; i < ExtendedMakeUp.Length; i++)
        {
            table[64 + makeUp.Length + i] = Parse(ExtendedMakeUp[i]);
        }

        return table;
    }

    private static Code Parse(string bits)
    {
        int value = 0;
        foreach (char c in bits)
        {
            value = (value << 1) | (c - '0');
        }

        return new Code(value, bits.Length);
    }

    /// <summary>
    /// Expands every code into all <see cref="LookupBits"/>-bit patterns it prefixes. A pattern claimed by two codes
    /// would mean the tables are not prefix-free, which is a programming error caught by the first decode.
    /// </summary>
    private static int[] BuildLookup(Code[] codes)
    {
        int[] lookup = new int[1 << LookupBits];
        for (int index = 0; index < codes.Length; index++)
        {
            Code code = codes[index];
            int shift = LookupBits - code.Length;
            int first = code.Bits << shift;
            for (int pattern = first; pattern < first + (1 << shift); pattern++)
            {
                if (lookup[pattern] != 0)
                {
                    throw new InvalidOperationException("CCITT: the Modified Huffman tables are not prefix-free");
                }

                lookup[pattern] = (code.Length << 16) | RunAt(index);
            }
        }

        return lookup;
    }

    /// <summary>One Huffman code: its value in the low <see cref="Length"/> bits.</summary>
    internal readonly record struct Code(int Bits, int Length);
}
