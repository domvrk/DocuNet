using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// Separable floating-point 8x8 DCT-II / DCT-III, computed directly from the orthonormal basis.
/// Accurate to well under one grey level; 2 x 512 multiply-adds per block, eight at a time where 256-bit
/// vectors are hardware accelerated.
/// </summary>
/// <remarks>
/// The vector and scalar paths are bit-identical: each vector lane accumulates the same products in the same
/// order as the scalar loop. Do not introduce fused multiply-add here; it skips the intermediate rounding, so
/// output would then depend on the CPU.
/// </remarks>
internal static class JpegDct
{
    /// <summary>Transposed basis: <c>[x * 8 + u] = DctBasis[u * 8 + x]</c>, so one sample's weights are contiguous.</summary>
    private static readonly float[] _transposedBasis = Transpose(JpegTables.DctBasis);

    /// <summary>
    /// Inverse DCT of dequantized coefficients (natural order) into level-shifted 8-bit samples written to
    /// <paramref name="output"/> with row pitch <paramref name="stride"/>.
    /// </summary>
    public static void Inverse(ReadOnlySpan<int> coefficients, Span<byte> output, int stride)
    {
        if (IsDcOnly(coefficients))
        {
            // Flat block: every sample equals DC / 8 (the basis value for u = v = 0 is 1/(2*sqrt 2), squared 1/8).
            byte flat = ClampToByte((coefficients[0] / 8f) + 128f);
            for (int y = 0; y < 8; y++)
            {
                output.Slice(y * stride, 8).Fill(flat);
            }

            return;
        }

        if (Vector256.IsHardwareAccelerated)
        {
            InverseVector256(coefficients, output, stride);
        }
        else
        {
            InverseScalar(coefficients, output, stride);
        }
    }

    /// <summary>Forward DCT of 64 level-shifted samples (natural order) into coefficients (natural order).</summary>
    public static void Forward(ReadOnlySpan<float> samples, Span<float> coefficients)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            ForwardVector256(samples, coefficients);
        }
        else
        {
            ForwardScalar(samples, coefficients);
        }
    }

    /// <summary>Portable reference implementation of <see cref="Inverse"/>, without the DC-only shortcut.</summary>
    internal static void InverseScalar(ReadOnlySpan<int> coefficients, Span<byte> output, int stride)
    {
        ReadOnlySpan<float> basis = JpegTables.DctBasis;
        Span<float> temp = stackalloc float[64];

        // Rows: temp[v, x] = sum_u B[u, x] * F[v, u]
        for (int v = 0; v < 8; v++)
        {
            for (int x = 0; x < 8; x++)
            {
                float sum = 0;
                for (int u = 0; u < 8; u++)
                {
                    sum += basis[(u * 8) + x] * coefficients[(v * 8) + u];
                }

                temp[(v * 8) + x] = sum;
            }
        }

        // Columns: f[y, x] = sum_v B[v, y] * temp[v, x]
        for (int y = 0; y < 8; y++)
        {
            Span<byte> outRow = output.Slice(y * stride, 8);
            for (int x = 0; x < 8; x++)
            {
                float sum = 0;
                for (int v = 0; v < 8; v++)
                {
                    sum += basis[(v * 8) + y] * temp[(v * 8) + x];
                }

                outRow[x] = ClampToByte(sum + 128f);
            }
        }
    }

    /// <summary>Vector implementation of <see cref="Inverse"/>, without the DC-only shortcut.</summary>
    internal static void InverseVector256(ReadOnlySpan<int> coefficients, Span<byte> output, int stride)
    {
        ReadOnlySpan<float> basis = JpegTables.DctBasis;
        Span<float> temp = stackalloc float[64];

        // Rows: temp[v, *] = sum_u F[v, u] * B[u, *]
        for (int v = 0; v < 8; v++)
        {
            ReadOnlySpan<int> row = coefficients.Slice(v * 8, 8);
            Vector256<float> sum = Vector256<float>.Zero;
            for (int u = 0; u < 8; u++)
            {
                sum += Vector256.Create(basis.Slice(u * 8, 8)) * Vector256.Create((float)row[u]);
            }

            sum.CopyTo(temp.Slice(v * 8, 8));
        }

        // Columns: f[y, *] = sum_v B[v, y] * temp[v, *]
        for (int y = 0; y < 8; y++)
        {
            Vector256<float> sum = Vector256<float>.Zero;
            for (int v = 0; v < 8; v++)
            {
                sum += Vector256.Create(basis[(v * 8) + y]) * Vector256.Create(temp.Slice(v * 8, 8));
            }

            // Same as ClampToByte: clamp to 0..255, then round half up by truncating value + 0.5.
            Vector256<float> clamped = Vector256.Min(
                Vector256.Max(sum + Vector256.Create(128f), Vector256<float>.Zero),
                Vector256.Create(255f));
            Vector256<int> rounded = Vector256.ConvertToInt32(clamped + Vector256.Create(0.5f));
            Vector128<ushort> words = Vector128.Narrow(rounded.GetLower(), rounded.GetUpper()).AsUInt16();
            Vector128.Narrow(words, words).GetLower().CopyTo(output.Slice(y * stride, 8));
        }
    }

    /// <summary>Portable reference implementation of <see cref="Forward"/>.</summary>
    internal static void ForwardScalar(ReadOnlySpan<float> samples, Span<float> coefficients)
    {
        ReadOnlySpan<float> basis = JpegTables.DctBasis;
        Span<float> temp = stackalloc float[64];

        // Rows: temp[y, u] = sum_x B[u, x] * f[y, x]
        for (int y = 0; y < 8; y++)
        {
            for (int u = 0; u < 8; u++)
            {
                float sum = 0;
                for (int x = 0; x < 8; x++)
                {
                    sum += basis[(u * 8) + x] * samples[(y * 8) + x];
                }

                temp[(y * 8) + u] = sum;
            }
        }

        // Columns: F[v, u] = sum_y B[v, y] * temp[y, u]
        for (int v = 0; v < 8; v++)
        {
            for (int u = 0; u < 8; u++)
            {
                float sum = 0;
                for (int y = 0; y < 8; y++)
                {
                    sum += basis[(v * 8) + y] * temp[(y * 8) + u];
                }

                coefficients[(v * 8) + u] = sum;
            }
        }
    }

    /// <summary>Vector implementation of <see cref="Forward"/>.</summary>
    internal static void ForwardVector256(ReadOnlySpan<float> samples, Span<float> coefficients)
    {
        ReadOnlySpan<float> basis = JpegTables.DctBasis;
        ReadOnlySpan<float> transposed = _transposedBasis;
        Span<float> temp = stackalloc float[64];

        // Rows: temp[y, *] = sum_x f[y, x] * B[*, x]
        for (int y = 0; y < 8; y++)
        {
            ReadOnlySpan<float> row = samples.Slice(y * 8, 8);
            Vector256<float> sum = Vector256<float>.Zero;
            for (int x = 0; x < 8; x++)
            {
                sum += Vector256.Create(transposed.Slice(x * 8, 8)) * Vector256.Create(row[x]);
            }

            sum.CopyTo(temp.Slice(y * 8, 8));
        }

        // Columns: F[v, *] = sum_y B[v, y] * temp[y, *]
        for (int v = 0; v < 8; v++)
        {
            Vector256<float> sum = Vector256<float>.Zero;
            for (int y = 0; y < 8; y++)
            {
                sum += Vector256.Create(basis[(v * 8) + y]) * Vector256.Create(temp.Slice(y * 8, 8));
            }

            sum.CopyTo(coefficients.Slice(v * 8, 8));
        }
    }

    private static float[] Transpose(ReadOnlySpan<float> matrix)
    {
        float[] result = new float[64];
        for (int row = 0; row < 8; row++)
        {
            for (int column = 0; column < 8; column++)
            {
                result[(column * 8) + row] = matrix[(row * 8) + column];
            }
        }

        return result;
    }

    private static bool IsDcOnly(ReadOnlySpan<int> coefficients)
    {
        for (int i = 1; i < 64; i++)
        {
            if (coefficients[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static byte ClampToByte(float value)
    {
        if (float.IsNaN(value) || value <= 0f)
        {
            return 0;
        }

        return value >= 255f ? (byte)255 : (byte)(value + 0.5f);
    }
}
