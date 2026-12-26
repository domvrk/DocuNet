using System.Runtime.Intrinsics;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// Reverses the optional prediction step of <c>/FlateDecode</c> and <c>/LZWDecode</c> (§7.4.4.4, Table 8).
/// </summary>
/// <remarks>
/// <para>
/// Prediction transforms each sample into its difference from a neighbour, which makes image rows and
/// cross-reference stream tables much more compressible. <c>/DecodeParms</c> controls it:
/// </para>
/// <list type="bullet">
///   <item><c>/Predictor</c>: 1 = none (default), 2 = TIFF Predictor 2, 10–15 = PNG predictors.</item>
///   <item><c>/Colors</c> (default 1), <c>/BitsPerComponent</c> (default 8), <c>/Columns</c> (default 1)
///         describe the row layout.</item>
/// </list>
/// <para>
/// With PNG predictors every row is prefixed with a filter-type byte (0 None, 1 Sub, 2 Up, 3 Average,
/// 4 Paeth); the value 10–15 in <c>/Predictor</c> only says "PNG", the per-row byte is authoritative.
/// </para>
/// </remarks>
internal static class PdfPredictor
{
    /// <summary>The largest accepted <c>/Colors</c> value (DeviceN allows at most 32 components; leave headroom).</summary>
    public const int MaxColors = 256;

    /// <summary>Applies the predictor described by <paramref name="decodeParms"/>, or returns <paramref name="data"/> unchanged.</summary>
    /// <exception cref="PdfFilterException">The parameters are invalid or the data does not fit them.</exception>
    public static byte[] Decode(byte[] data, PdfDictionary? decodeParms) => Decode(data, decodeParms, lenient: false);

    /// <summary>
    /// Like <see cref="Decode(byte[], PdfDictionary?)"/>; with <paramref name="lenient"/> set, PNG-predicted data that
    /// ends with an incomplete row (a truncated stream) yields its complete rows instead of failing.
    /// </summary>
    internal static byte[] Decode(byte[] data, PdfDictionary? decodeParms, bool lenient)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (decodeParms is null || !decodeParms.TryGetInt("Predictor", out int predictor) || predictor <= 1)
        {
            return data;
        }

        int colors = ReadParameter(decodeParms, "Colors", 1);
        int bitsPerComponent = ReadParameter(decodeParms, "BitsPerComponent", 8);
        int columns = ReadParameter(decodeParms, "Columns", 1);

        return predictor switch
        {
            2 => DecodeTiff(data, colors, bitsPerComponent, columns),
            >= 10 and <= 15 => DecodePng(data, colors, bitsPerComponent, columns, lenient),
            _ => throw new PdfFilterException($"Unsupported /Predictor {predictor}"),
        };
    }

    /// <summary>
    /// The size of the predicted data that decodes to <paramref name="decodedLength"/> bytes: PNG predictors add a filter
    /// type byte to every row. This only sizes buffers, so invalid parameters are not reported here but give 0 (unknown).
    /// </summary>
    internal static long GetEncodedLength(long decodedLength, PdfDictionary? decodeParms)
    {
        if (decodedLength <= 0 || decodeParms is null || !decodeParms.TryGetInt("Predictor", out int predictor) || predictor < 10)
        {
            return decodedLength;
        }

        if (!decodeParms.TryGetInt("Colors", out int colors))
        {
            colors = 1;
        }

        if (!decodeParms.TryGetInt("BitsPerComponent", out int bitsPerComponent))
        {
            bitsPerComponent = 8;
        }

        if (!decodeParms.TryGetInt("Columns", out int columns))
        {
            columns = 1;
        }

        if (colors is < 1 or > MaxColors || bitsPerComponent is < 1 or > 16 || columns < 1)
        {
            return 0;
        }

        long rowLength = ((long)colors * bitsPerComponent * columns + 7) / 8;
        long rows = (decodedLength + rowLength - 1) / rowLength;
        return rows * (rowLength + 1);
    }

    /// <summary>
    /// Reverses PNG row filters. Input rows are <c>1 + rowLength</c> bytes (filter type + data). When
    /// <paramref name="lenient"/> is true, an incomplete last row is dropped.
    /// </summary>
    /// <exception cref="PdfFilterException">
    /// The parameters are invalid, the input ends with an incomplete row, or a row has an unknown filter type.
    /// </exception>
    internal static byte[] DecodePng(ReadOnlySpan<byte> data, int colors, int bitsPerComponent, int columns, bool lenient)
    {
        int rowLength = GetRowLength(colors, bitsPerComponent, columns);
        if (data.IsEmpty)
        {
            return [];
        }

        // Validate the layout against the input before allocating anything sized by the parameters.
        int stride = rowLength + 1;
        if (data.Length % stride != 0)
        {
            if (!lenient)
            {
                throw new PdfFilterException($"PNG predictor: {data.Length} bytes is not a whole number of {stride}-byte rows");
            }

            // Lenient (truncated data): decode the complete rows; the caller pads what is missing.
            data = data[..(data.Length / stride * stride)];
            if (data.IsEmpty)
            {
                return [];
            }
        }

        int bytesPerPixel = Math.Max(1, (colors * bitsPerComponent + 7) / 8);
        int rowCount = data.Length / stride;
        var output = new byte[rowCount * rowLength];
        ReadOnlySpan<byte> previous = new byte[rowLength]; // the row "above" the first row is all zeros

        for (int row = 0; row < rowCount; row++)
        {
            int inputStart = row * stride;
            Span<byte> current = output.AsSpan(row * rowLength, rowLength);
            data.Slice(inputStart + 1, rowLength).CopyTo(current);

            // The filter type is constant for a row, so select the loop once instead of testing it per byte.
            byte filterType = data[inputStart];
            switch (filterType)
            {
                case 0: // None
                    break;
                case 1:
                    UndoSub(current, bytesPerPixel);
                    break;
                case 2:
                    UndoUp(current, previous);
                    break;
                case 3:
                    UndoAverage(current, previous, bytesPerPixel);
                    break;
                case 4:
                    UndoPaeth(current, previous, bytesPerPixel);
                    break;
                default:
                    throw new PdfFilterException($"PNG predictor: unknown row filter type {filterType} in row {row}");
            }

            previous = current;
        }

        return output;
    }

    /// <summary>Reverses PNG Sub: each byte was stored as the difference from the byte one pixel to its left.</summary>
    private static void UndoSub(Span<byte> row, int bytesPerPixel)
    {
        for (int i = bytesPerPixel; i < row.Length; i++)
        {
            row[i] += row[i - bytesPerPixel];
        }
    }

    /// <summary>
    /// Reverses PNG Up: each byte was stored as the difference from the byte above. Bytes in a row do not depend on
    /// each other, so whole vectors are added at a time (byte lanes wrap modulo 256, as the filter requires).
    /// </summary>
    private static void UndoUp(Span<byte> row, ReadOnlySpan<byte> previous)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            for (; i <= row.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            {
                Span<byte> target = row.Slice(i, Vector256<byte>.Count);
                (Vector256.Create<byte>(target) + Vector256.Create(previous.Slice(i, Vector256<byte>.Count))).CopyTo(target);
            }
        }

        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= row.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                Span<byte> target = row.Slice(i, Vector128<byte>.Count);
                (Vector128.Create<byte>(target) + Vector128.Create(previous.Slice(i, Vector128<byte>.Count))).CopyTo(target);
            }
        }

        for (; i < row.Length; i++)
        {
            row[i] += previous[i];
        }
    }

    /// <summary>Reverses PNG Average: the prediction is the mean of the left and above bytes, rounded down.</summary>
    private static void UndoAverage(Span<byte> row, ReadOnlySpan<byte> previous, int bytesPerPixel)
    {
        // The first pixel has no left neighbour (it counts as zero). A row always holds at least one pixel.
        for (int i = 0; i < bytesPerPixel; i++)
        {
            row[i] += (byte)(previous[i] >> 1);
        }

        for (int i = bytesPerPixel; i < row.Length; i++)
        {
            row[i] += (byte)((row[i - bytesPerPixel] + previous[i]) >> 1);
        }
    }

    /// <summary>Reverses PNG Paeth: the prediction is the left, above or upper-left byte (see <see cref="Paeth"/>).</summary>
    private static void UndoPaeth(Span<byte> row, ReadOnlySpan<byte> previous, int bytesPerPixel)
    {
        // For the first pixel left and upper-left are zero, for which Paeth always selects the byte above.
        for (int i = 0; i < bytesPerPixel; i++)
        {
            row[i] += previous[i];
        }

        for (int i = bytesPerPixel; i < row.Length; i++)
        {
            row[i] += (byte)Paeth(row[i - bytesPerPixel], previous[i], previous[i - bytesPerPixel]);
        }
    }

    /// <summary>Reverses TIFF Predictor 2: each sample was stored as the difference from the sample to its left.</summary>
    /// <exception cref="PdfFilterException">The parameters are invalid.</exception>
    public static byte[] DecodeTiff(ReadOnlySpan<byte> data, int colors, int bitsPerComponent, int columns)
    {
        int rowLength = GetRowLength(colors, bitsPerComponent, columns);
        byte[] output = data.ToArray(); // the output is exactly as large as the input

        for (int rowStart = 0; rowStart < output.Length; rowStart += rowLength)
        {
            Span<byte> row = output.AsSpan(rowStart, Math.Min(rowLength, output.Length - rowStart));
            switch (bitsPerComponent)
            {
                case 8:
                    for (int i = colors; i < row.Length; i++)
                    {
                        row[i] += row[i - colors];
                    }

                    break;

                case 16:
                    for (int i = colors * 2; i + 1 < row.Length; i += 2)
                    {
                        int sum = ((row[i] << 8) | row[i + 1]) + ((row[i - colors * 2] << 8) | row[i - colors * 2 + 1]);
                        row[i] = (byte)(sum >> 8);
                        row[i + 1] = (byte)sum;
                    }

                    break;

                default: // 1, 2 or 4 (validated by GetRowLength)
                    DecodeTiffSubByteRow(row, colors, bitsPerComponent, columns);
                    break;
            }
        }

        return output;
    }

    /// <summary>
    /// TIFF predictor for 1, 2 or 4 bits per component: samples are packed several per byte. Each sample's left
    /// neighbour of the same component is the sample <paramref name="colors"/> positions earlier, which has already
    /// been decoded in place, so no per-component history buffer is needed (any component count works).
    /// </summary>
    private static void DecodeTiffSubByteRow(Span<byte> row, int colors, int bitsPerComponent, int columns)
    {
        int mask = (1 << bitsPerComponent) - 1;
        long sampleCount = Math.Min((long)colors * columns, (long)row.Length * 8 / bitsPerComponent);

        for (long sample = colors; sample < sampleCount; sample++)
        {
            int value = (ReadSample(row, sample, bitsPerComponent) + ReadSample(row, sample - colors, bitsPerComponent)) & mask;
            long bitOffset = sample * bitsPerComponent;
            int shift = 8 - bitsPerComponent - (int)(bitOffset & 7);
            ref byte target = ref row[(int)(bitOffset >> 3)];
            target = (byte)((target & ~(mask << shift)) | (value << shift));
        }
    }

    private static int ReadSample(ReadOnlySpan<byte> row, long sample, int bitsPerComponent)
    {
        long bitOffset = sample * bitsPerComponent;
        int shift = 8 - bitsPerComponent - (int)(bitOffset & 7);
        return (row[(int)(bitOffset >> 3)] >> shift) & ((1 << bitsPerComponent) - 1);
    }

    /// <summary>Validates the row layout and returns the number of bytes per row (excluding a PNG filter byte).</summary>
    private static int GetRowLength(int colors, int bitsPerComponent, int columns)
    {
        if (colors is < 1 or > MaxColors)
        {
            throw new PdfFilterException($"Predictor: /Colors {colors} is outside 1..{MaxColors}");
        }

        if (bitsPerComponent is not (1 or 2 or 4 or 8 or 16))
        {
            throw new PdfFilterException($"Predictor: /BitsPerComponent {bitsPerComponent} must be 1, 2, 4, 8 or 16");
        }

        if (columns < 1)
        {
            throw new PdfFilterException($"Predictor: /Columns {columns} must be positive");
        }

        long rowLength = ((long)colors * bitsPerComponent * columns + 7) / 8;
        if (rowLength >= int.MaxValue)
        {
            throw new PdfFilterException("Predictor: row length is too large");
        }

        return (int)rowLength;
    }

    private static int ReadParameter(PdfDictionary decodeParms, string key, int defaultValue)
    {
        if (!decodeParms.ContainsKey(key))
        {
            return defaultValue;
        }

        return decodeParms.TryGetInt(key, out int value)
            ? value
            : throw new PdfFilterException($"Predictor: /{key} is not an integer");
    }

    /// <summary>The PNG Paeth predictor: whichever of left/up/upper-left is closest to <c>left + up − upLeft</c>.</summary>
    private static int Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int distanceLeft = Math.Abs(estimate - left);
        int distanceUp = Math.Abs(estimate - up);
        int distanceUpLeft = Math.Abs(estimate - upLeft);

        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return left;
        }

        return distanceUp <= distanceUpLeft ? up : upLeft;
    }
}
