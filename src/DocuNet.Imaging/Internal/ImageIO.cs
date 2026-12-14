using System.Buffers.Binary;
using System.IO.Compression;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Internal;

/// <summary>Shared helpers for reading inputs, enforcing budgets and inflating zlib data.</summary>
internal static class ImageIO
{
    /// <summary>Reads the remainder of <paramref name="input"/> into memory, refusing inputs over the budget.</summary>
    public static byte[] ReadAll(Stream input, ImageDecodeLimits limits, string format)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (input.CanSeek)
        {
            long remaining = input.Length - input.Position;
            if (remaining > limits.MaxInputBytes)
            {
                throw ImageCodecException.LimitExceeded($"{format}: input of {remaining} bytes exceeds the {limits.MaxInputBytes} byte limit");
            }
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > limits.MaxInputBytes)
            {
                throw ImageCodecException.LimitExceeded($"{format}: input exceeds the {limits.MaxInputBytes} byte limit");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Validates image dimensions against the limits.</summary>
    public static void CheckDimensions(long width, long height, ImageDecodeLimits limits, string format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ImageCodecException($"{format}: invalid image size {width}x{height}");
        }

        if (width > limits.MaxWidth || height > limits.MaxHeight)
        {
            throw ImageCodecException.LimitExceeded(
                $"{format}: image size {width}x{height} exceeds the {limits.MaxWidth}x{limits.MaxHeight} limit");
        }
    }

    /// <summary>Validates that a buffer of <paramref name="bytes"/> bytes may be allocated, returning it as an int.</summary>
    public static int CheckBuffer(long bytes, ImageDecodeLimits limits, string format, string what)
    {
        if (bytes < 0 || bytes > limits.MaxPixelBufferBytes || bytes > Array.MaxLength)
        {
            throw ImageCodecException.LimitExceeded($"{format}: {what} of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }

        return (int)bytes;
    }

    /// <summary>Checks the pixel buffer needed for a <paramref name="pixelFormat"/> image of the given size.</summary>
    public static int CheckPixelBuffer(int width, int height, PixelFormat pixelFormat, ImageDecodeLimits limits, string format)
    {
        long stride = pixelFormat == PixelFormat.Mono1
            ? (width + 7L) / 8
            : (long)width * (pixelFormat.GetBitsPerPixel() / 8);
        return CheckBuffer(stride * height, limits, format, "pixel buffer");
    }

    /// <summary>
    /// Inflates a zlib stream into exactly <paramref name="output"/>.Length bytes and verifies that the stream
    /// ends there: no further decompressed bytes may follow, and the trailing Adler-32 checksum (the last four
    /// bytes of <paramref name="compressed"/>) must match the produced data.
    /// </summary>
    /// <remarks>
    /// At most one byte beyond the buffer is ever inflated (to detect overlong data), so a decompression bomb
    /// costs no more than the buffer itself.
    /// </remarks>
    /// <exception cref="ImageCodecException">The data is corrupt, truncated, overlong or fails its checksum.</exception>
    public static void InflateExact(ReadOnlyMemory<byte> compressed, Span<byte> output, string format, string what)
    {
        if (compressed.Length < 6)
        {
            throw new ImageCodecException($"{format}: {what} is truncated (zlib stream too short)");
        }

        try
        {
            using var source = new ReadOnlyMemoryStream(compressed);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress);

            int total = 0;
            while (total < output.Length)
            {
                int read = inflater.Read(output[total..]);
                if (read == 0)
                {
                    throw new ImageCodecException($"{format}: {what} is truncated ({total} of {output.Length} bytes)");
                }

                total += read;
            }

            Span<byte> probe = stackalloc byte[1];
            if (inflater.Read(probe) != 0)
            {
                throw new ImageCodecException($"{format}: {what} holds more data than the expected {output.Length} bytes");
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ImageCodecException($"{format}: corrupt deflate data in {what} ({ex.Message})", ex);
        }

        uint stored = BinaryPrimitives.ReadUInt32BigEndian(compressed.Span[^4..]);
        if (stored != Adler32(output))
        {
            throw new ImageCodecException($"{format}: Adler-32 mismatch in {what} (missing or corrupt zlib trailer)");
        }
    }

    /// <summary>The Adler-32 checksum (RFC 1950 §8.2) of <paramref name="data"/>.</summary>
    public static uint Adler32(ReadOnlySpan<byte> data)
    {
        const uint Mod = 65521;
        const int MaxBlock = 5552; // largest n for which 255n(n+1)/2 + (n+1)(Mod-1) fits in 32 bits
        uint a = 1;
        uint b = 0;
        while (!data.IsEmpty)
        {
            int n = Math.Min(MaxBlock, data.Length);
            foreach (byte value in data[..n])
            {
                a += value;
                b += a;
            }

            a %= Mod;
            b %= Mod;
            data = data[n..];
        }

        return (b << 16) | a;
    }

    /// <summary>
    /// Inflates a zlib stream of unknown decompressed size, refusing (returning null) once the output would exceed
    /// <paramref name="maxBytes"/>, and returning null for corrupt, truncated or overlong data. At most
    /// <paramref name="maxBytes"/> + 1 bytes are ever produced, so a decompression bomb costs no more than the budget.
    /// </summary>
    /// <remarks>
    /// The stream must be complete: it is read through to its end, and the Adler-32 trailer (the last four bytes of
    /// <paramref name="compressed"/>, so nothing may follow it) must match the inflated data. A truncated stream, which
    /// an inflater reports as a plain end of data, or one followed by stray bytes, is therefore rejected.
    /// </remarks>
    public static byte[]? TryInflateBounded(ReadOnlyMemory<byte> compressed, int maxBytes)
    {
        if (compressed.Length < 6 || maxBytes <= 0)
        {
            return null;
        }

        long limit = maxBytes + 1L; // 64-bit: maxBytes may be int.MaxValue
        try
        {
            using var source = new ReadOnlyMemoryStream(compressed);
            using var inflater = new ZLibStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            byte[] chunk = new byte[(int)Math.Min(81920L, limit)];
            int read;
            while ((read = inflater.Read(chunk, 0, (int)Math.Min(chunk.Length, limit - output.Length))) > 0)
            {
                output.Write(chunk, 0, read);
                if (output.Length > maxBytes)
                {
                    return null;
                }
            }

            if (output.Length == 0)
            {
                return null;
            }

            byte[] data = output.ToArray();
            uint stored = BinaryPrimitives.ReadUInt32BigEndian(compressed.Span[^4..]);
            return stored == Adler32(data) ? data : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attaches a decoded ICC profile to a freshly decoded (so owned) image whose source samples have the color family
    /// of its pixel format (see <see cref="AttachIccProfile(RasterImage, byte[], bool)"/>).
    /// </summary>
    public static RasterImage AttachIccProfile(RasterImage image, byte[]? profile) =>
        AttachIccProfile(image, profile, sourceGray: image.Format is PixelFormat.Gray8 or PixelFormat.Mono1);

    /// <summary>
    /// Attaches a decoded ICC profile to a freshly decoded (so owned) image, validating it structurally and against the
    /// color space of the <em>source</em> samples (<paramref name="sourceGray"/>: one gray channel, else RGB) before any
    /// alpha or transparency expansion. A gray profile on gray samples expanded to RGB is applied (to sRGB) instead of
    /// attached. See <see cref="Color.IccColorConverter.AttachSourceProfile"/>.
    /// </summary>
    public static RasterImage AttachIccProfile(RasterImage image, byte[]? profile, bool sourceGray) =>
        Color.IccColorConverter.AttachSourceProfile(image, profile, sourceGray ? Color.IccColorSpace.Gray : Color.IccColorSpace.Rgb);

    /// <summary>
    /// True when <paramref name="image"/> has a structurally valid ICC profile that may be written for an encoded image
    /// whose channels are gray (<paramref name="grayChannels"/>) or RGB.
    /// </summary>
    public static bool ShouldWriteIccProfile(RasterImage image, bool grayChannels) =>
        image.HasIccProfile
        && Color.IccProfile.IsStructurallyValid(image.IccProfile, out Color.IccColorSpace colorSpace)
        && colorSpace == (grayChannels ? Color.IccColorSpace.Gray : Color.IccColorSpace.Rgb);

    /// <summary>Compresses <paramref name="data"/> as a zlib stream.</summary>
    public static byte[] ZlibCompress(ReadOnlySpan<byte> data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    /// <summary>Returns the first page of a document as a raster, for single-image encoders.</summary>
    public static RasterImage RenderFirstPage(Document document, double dpi, string format)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.PageCount == 0)
        {
            throw new ArgumentException($"{format}: the document has no pages to encode", nameof(document));
        }

        return document.Pages[0].RenderToRaster(dpi);
    }

    /// <summary>
    /// Returns a decoded DPI unchanged when it is positive and finite, or 72 otherwise. Values are deliberately
    /// not rounded, so a resolution stored in metric units (e.g. 3780 pixels per metre = 96.012 DPI) is preserved.
    /// </summary>
    public static double SanitizeDpi(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 72.0;

    /// <summary>A minimal read-only stream over memory, so inflaters can read without copying the input.</summary>
    private sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = Math.Min(buffer.Length, data.Length - _position);
            data.Span.Slice(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override void Flush()
        {
            // Read-only: nothing to flush.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
