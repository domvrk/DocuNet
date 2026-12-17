namespace DocuNet.Core.Imaging;

/// <summary>Error-diffusion dithering to <see cref="PixelFormat.Mono1"/>.</summary>
internal static class RasterDither
{
    /// <summary>
    /// Converts <paramref name="source"/> to packed <see cref="PixelFormat.Mono1"/> pixels with Floyd–Steinberg error
    /// diffusion and returns the new buffer (zero padding bits). Each row is first reduced to BT.601 gray luminance
    /// (as <see cref="RasterImage.ConvertTo(PixelFormat, byte)"/> does); a pixel whose luminance plus the diffused
    /// error is at least <paramref name="threshold"/> becomes white.
    /// </summary>
    public static byte[] FloydSteinberg(RasterImage source, byte threshold)
    {
        int width = source.Width;
        int stride = PixelFormat.Mono1.CalculateStride(width);
        byte[] destination = new byte[PixelFormat.Mono1.CalculateBufferSize(width, source.Height)];
        byte[] gray = new byte[width];

        // Errors for the current and next row, offset by one so x - 1 and x + 1 never need bounds checks.
        float[] current = new float[width + 2];
        float[] next = new float[width + 2];

        for (int y = 0; y < source.Height; y++)
        {
            ReadOnlySpan<byte> srcRow = source.GetReadOnlyRowSpan(y);
            if (source.Format == PixelFormat.Gray8)
            {
                srcRow[..width].CopyTo(gray);
            }
            else
            {
                RasterImage.ConvertScanline(srcRow, source.Format, gray, PixelFormat.Gray8, width, threshold);
            }

            Span<byte> dstRow = destination.AsSpan(y * stride, stride);
            for (int x = 0; x < width; x++)
            {
                float value = gray[x] + current[x + 1];
                float output = value >= threshold ? 255f : 0f;
                if (output > 0f)
                {
                    dstRow[x >> 3] |= (byte)(0x80 >> (x & 7));
                }

                float error = value - output;
                current[x + 2] += error * (7f / 16f);
                next[x] += error * (3f / 16f);
                next[x + 1] += error * (5f / 16f);
                next[x + 2] += error * (1f / 16f);
            }

            (current, next) = (next, current);
            Array.Clear(next);
        }

        return destination;
    }
}
