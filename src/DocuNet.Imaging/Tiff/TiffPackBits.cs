namespace DocuNet.Imaging.Tiff;

/// <summary>PackBits run-length coding (TIFF 6.0 §9).</summary>
/// <remarks>
/// A header byte <c>n</c> is followed by either <c>n + 1</c> literal bytes (0..127) or one byte repeated
/// <c>1 - n</c> times (-127..-1); -128 is a no-op.
/// </remarks>
internal static class TiffPackBits
{
    /// <summary>
    /// Decodes into <paramref name="output"/> (a whole number of <paramref name="rowBytes"/>-byte rows), returning
    /// the bytes produced; stops once the output is full, and returns fewer bytes only when the input runs out.
    /// </summary>
    /// <exception cref="ImageCodecException">
    /// A run needs more input bytes than remain, or crosses a row boundary (TIFF packs every row separately).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static int Decode(ReadOnlySpan<byte> input, Span<byte> output, int rowBytes, CancellationToken cancellationToken = default)
    {
        int i = 0;
        int o = 0;
        uint runs = 0;
        while (o < output.Length && i < input.Length)
        {
            if ((runs++ & 0xFFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int n = (sbyte)input[i++];
            if (n == -128)
            {
                continue; // no-op
            }

            int count = n >= 0 ? n + 1 : 1 - n;
            int rowEnd = ((o / rowBytes) + 1) * rowBytes;
            if (count > rowEnd - o)
            {
                throw new ImageCodecException("TIFF: PackBits run crosses a row boundary or overruns the strip");
            }

            if (n >= 0)
            {
                if (count > input.Length - i)
                {
                    throw new ImageCodecException("TIFF: PackBits literal run is longer than the remaining data");
                }

                input.Slice(i, count).CopyTo(output[o..]);
                i += count;
            }
            else
            {
                if (i >= input.Length)
                {
                    throw new ImageCodecException("TIFF: PackBits repeat run is missing its value byte");
                }

                output.Slice(o, count).Fill(input[i++]);
            }

            o += count;
        }

        return o;
    }

    /// <summary>Encodes one row (TIFF requires each row to be packed separately).</summary>
    public static void EncodeRow(ReadOnlySpan<byte> row, MemoryStream output)
    {
        int i = 0;
        while (i < row.Length)
        {
            int run = RunLength(row, i);
            if (run >= 3)
            {
                output.WriteByte((byte)(sbyte)(1 - run));
                output.WriteByte(row[i]);
                i += run;
                continue;
            }

            // Literal block: up to 128 bytes, ending before the next run of 3 or more.
            int start = i;
            while (i < row.Length && i - start < 128 && RunLength(row, i) < 3)
            {
                i++;
            }

            output.WriteByte((byte)(i - start - 1));
            output.Write(row[start..i]);
        }
    }

    private static int RunLength(ReadOnlySpan<byte> row, int start)
    {
        int end = start + 1;
        while (end < row.Length && end - start < 128 && row[end] == row[start])
        {
            end++;
        }

        return end - start;
    }
}
