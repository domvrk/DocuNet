namespace DocuNet.Imaging.Tests;

/// <summary>
/// Independent LZW encoder (9–12 bit codes, MSB first) shared between the imaging and PDF test suites so decoders are
/// checked against an independent encoder rather than only against themselves.
/// </summary>
internal static class LzwTestEncoder
{
    /// <summary>
    /// Encodes <paramref name="data"/> using the code-width schedule for <paramref name="earlyChange"/>. Starts with a
    /// clear-table code, ends with end-of-data, and optionally emits an extra clear-table code before byte
    /// <paramref name="clearBefore"/>.
    /// </summary>
    public static byte[] Encode(byte[] data, int earlyChange = 1, int clearBefore = -1)
    {
        var output = new List<byte>();
        long bitBuffer = 0;
        int bitCount = 0;
        var table = new Dictionary<(int Prefix, byte Suffix), int>();
        int codesSinceClear = 0;

        void Emit(int code)
        {
            int width = 9;
            while (width < 12 && 257 + codesSinceClear + earlyChange >= 1 << width)
            {
                width++;
            }

            bitBuffer = (bitBuffer << width) | (uint)code;
            bitCount += width;
            while (bitCount >= 8)
            {
                output.Add((byte)(bitBuffer >> (bitCount - 8)));
                bitCount -= 8;
            }
        }

        Emit(256);
        int current = -1;
        for (int i = 0; i < data.Length; i++)
        {
            if (i == clearBefore && current >= 0)
            {
                Emit(current);
                codesSinceClear++;
                Emit(256);
                table.Clear();
                codesSinceClear = 0;
                current = -1;
            }

            byte b = data[i];
            if (current < 0)
            {
                current = b;
            }
            else if (table.TryGetValue((current, b), out int code))
            {
                current = code;
            }
            else
            {
                Emit(current);
                codesSinceClear++;
                if (258 + table.Count < 4096)
                {
                    table[(current, b)] = 258 + table.Count;
                }

                current = b;
            }
        }

        if (current >= 0)
        {
            Emit(current);
            codesSinceClear++;
        }

        Emit(257);
        if (bitCount > 0)
        {
            output.Add((byte)(bitBuffer << (8 - bitCount)));
        }

        return [.. output];
    }
}
