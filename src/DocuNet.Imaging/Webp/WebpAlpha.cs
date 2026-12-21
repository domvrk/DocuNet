namespace DocuNet.Imaging.Webp;

/// <summary>
/// Decoder of the <c>ALPH</c> chunk of a lossy WebP (RFC 9649 §2.7.1.2): raw or VP8L-compressed alpha, then the
/// horizontal, vertical or gradient filter undone. Level reduction (pre-processing) needs no decoding step.
/// </summary>
internal static class WebpAlpha
{
    /// <summary>Decodes the alpha plane (<paramref name="width"/> x <paramref name="height"/> bytes) of an <c>ALPH</c> chunk.</summary>
    /// <exception cref="ImageCodecException">The chunk is malformed or truncated.</exception>
    public static byte[] Decode(byte[] data, int offset, int length, int width, int height, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        if (length < 1)
        {
            throw new ImageCodecException("WebP: empty ALPH chunk");
        }

        int header = data[offset];
        int method = header & 3;
        int filter = (header >> 2) & 3;
        int preprocessing = (header >> 4) & 3;
        // The top two bits are reserved (RFC 9649 §2.7.1.2): readers ignore them.
        if (method > 1 || preprocessing > 1)
        {
            throw new ImageCodecException("WebP: unsupported ALPH chunk header");
        }

        int count = width * height;
        byte[] alpha = new byte[count];
        if (method == 0)
        {
            if (length - 1 < count)
            {
                throw new ImageCodecException("WebP: the ALPH data is truncated");
            }

            Array.Copy(data, offset + 1, alpha, 0, count);
        }
        else
        {
            uint[] argb = Vp8LDecoder.DecodeHeaderless(data, offset + 1, length - 1, width, height, limits, cancellationToken);
            for (int i = 0; i < count; i++)
            {
                alpha[i] = (byte)(argb[i] >> 8);
            }
        }

        Unfilter(alpha, width, height, filter);
        return alpha;
    }

    /// <summary>Undoes an alpha filter in place: 1 horizontal, 2 vertical, 3 gradient (0 none).</summary>
    internal static void Unfilter(byte[] alpha, int width, int height, int filter)
    {
        if (filter == 0)
        {
            return;
        }

        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int previous = row - width;
            if (y == 0 || filter == 1)
            {
                // Left prediction; the first pixel of a row is predicted from the one above (0 on the first row).
                int prediction = y == 0 ? 0 : alpha[previous];
                for (int x = 0; x < width; x++)
                {
                    prediction = (byte)(prediction + alpha[row + x]);
                    alpha[row + x] = (byte)prediction;
                }
            }
            else if (filter == 2)
            {
                for (int x = 0; x < width; x++)
                {
                    alpha[row + x] = (byte)(alpha[previous + x] + alpha[row + x]);
                }
            }
            else
            {
                int left = alpha[previous];
                int topLeft = left;
                for (int x = 0; x < width; x++)
                {
                    int top = alpha[previous + x];
                    int gradient = left + top - topLeft;
                    gradient = Math.Clamp(gradient, 0, 255);
                    left = (byte)(alpha[row + x] + gradient);
                    alpha[row + x] = (byte)left;
                    topLeft = top;
                }
            }
        }
    }
}
