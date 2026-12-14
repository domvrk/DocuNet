namespace DocuNet.Imaging.Jpeg;

/// <summary>
/// Separable floating-point 8x8 DCT-II / DCT-III, computed directly from the orthonormal basis.
/// Accurate to well under one grey level; 2 x 512 multiply-adds per block.
/// </summary>
internal static class JpegDct
{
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

    /// <summary>Forward DCT of 64 level-shifted samples (natural order) into coefficients (natural order).</summary>
    public static void Forward(ReadOnlySpan<float> samples, Span<float> coefficients)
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
