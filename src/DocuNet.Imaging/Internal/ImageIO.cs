using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Internal;

/// <summary>Shared helpers for reading inputs, enforcing budgets and inflating zlib data.</summary>
internal static class ImageIO
{
    /// <summary>
    /// The byte budget for an input read whole into one array: <see cref="ImageDecodeLimits.MaxInputBytes"/>, capped at
    /// <see cref="Array.MaxLength"/>.
    /// </summary>
    internal static long BufferedInputBudget(ImageDecodeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return Math.Min(limits.MaxInputBytes, Array.MaxLength); // MaxInputBytes is validated non-negative on init
    }

    /// <summary>
    /// Reads the remainder of <paramref name="input"/> into memory, refusing inputs over the budget (see
    /// <see cref="BufferedInputBudget"/>); at most one byte past it is ever read. A seekable input's remaining length is
    /// checked against the budget before anything is read, and the buffer is sized from it, so a well-behaved seekable
    /// input is read into one exactly sized array without growing or copying.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the budget.</exception>
    public static byte[] ReadAll(Stream input, ImageDecodeLimits limits, string format)
    {
        ArgumentNullException.ThrowIfNull(input);
        long maxBytes = BufferedInputBudget(limits);
        int expected = CheckSeekableRemaining(input, maxBytes, format);

        using var buffer = new MemoryStream(expected);
        byte[] chunk = new byte[81920];
        while (true)
        {
            int read = input.Read(chunk, 0, ReadSize(maxBytes - buffer.Length, chunk.Length));
            if (read <= 0)
            {
                break;
            }

            CheckRead(read, maxBytes - buffer.Length, maxBytes, format);
            buffer.Write(chunk, 0, read);
        }

        // Exactly filled (the usual case for a seekable input): hand over the array itself instead of copying it.
        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }

    /// <summary>
    /// Reads the remainder of <paramref name="input"/> into memory with asynchronous reads only, refusing inputs over
    /// the budget (see <see cref="BufferedInputBudget"/>); at most one byte past it is ever read.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the budget.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask<byte[]> ReadAllAsync(Stream input, ImageDecodeLimits limits, string format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        long maxBytes = BufferedInputBudget(limits);
        cancellationToken.ThrowIfCancellationRequested();
        int expected = CheckSeekableRemaining(input, maxBytes, format);

        using var buffer = new MemoryStream(expected);
        byte[] chunk = new byte[81920];
        while (true)
        {
            int read = await input.ReadAsync(chunk.AsMemory(0, ReadSize(maxBytes - buffer.Length, chunk.Length)), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            CheckRead(read, maxBytes - buffer.Length, maxBytes, format);
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false); // in memory: completes synchronously
        }

        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }

    /// <summary>
    /// Rejects a seekable input whose remaining length exceeds <paramref name="maxBytes"/>; returns that length (0 for a
    /// non-seekable input) as the initial buffer size.
    /// </summary>
    public static int CheckSeekableRemaining(Stream input, long maxBytes, string format)
    {
        if (!input.CanSeek)
        {
            return 0;
        }

        long remaining = Math.Max(0, input.Length - input.Position);
        if (remaining > maxBytes)
        {
            throw ImageCodecException.LimitExceeded($"{format}: input of {remaining} bytes exceeds the {maxBytes} byte limit");
        }

        return (int)remaining; // maxBytes never exceeds Array.MaxLength
    }

    /// <summary>How much to ask for: a full chunk, or one byte past the remaining <paramref name="budget"/> to detect a longer input.</summary>
    private static int ReadSize(long budget, int chunkLength) => budget >= chunkLength ? chunkLength : (int)(budget + 1);

    /// <summary>Rejects a read larger than the remaining budget (compared before adding, so nothing can overflow).</summary>
    private static void CheckRead(int read, long budget, long maxBytes, string format)
    {
        if (read > budget)
        {
            throw ImageCodecException.LimitExceeded($"{format}: input exceeds the {maxBytes} byte limit");
        }
    }

    /// <summary>
    /// Runs a synchronous encoder against an in-memory buffer and copies the result to <paramref name="output"/> with
    /// one asynchronous write (then an asynchronous flush), so the caller's stream sees no synchronous I/O. For the
    /// single-image formats, whose encoded size is bounded by one page.
    /// </summary>
    public static async ValueTask EncodeBufferedAsync(Stream output, Action<Stream> encode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        encode(buffer);
        cancellationToken.ThrowIfCancellationRequested();
        await output.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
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
            throw ImageCodecException.PixelLimitExceeded($"{format}: {what} of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }

        return (int)bytes;
    }

    /// <summary>Checks the pixel buffer needed for a <paramref name="pixelFormat"/> image of the given size.</summary>
    public static int CheckPixelBuffer(int width, int height, PixelFormat pixelFormat, ImageDecodeLimits limits, string format)
    {
        long stride = pixelFormat == PixelFormat.Mono1
            ? (width + 7L) / 8
            : (long)width * (pixelFormat.GetBitsPerPixel() / 8);
        Int128 bytes = (Int128)stride * height;
        if (bytes < 0 || bytes > limits.MaxPixelBufferBytes || bytes > Array.MaxLength)
        {
            throw ImageCodecException.PixelLimitExceeded($"{format}: pixel buffer of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }

        return (int)bytes;
    }

    /// <summary>How many bytes are inflated between two checks of the cancellation token.</summary>
    private const int InflateChunk = 1024 * 1024;

    /// <summary>How many bytes are compressed between two checks of the cancellation token.</summary>
    private const int DeflateChunk = 256 * 1024;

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
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static void InflateExact(
        ReadOnlyMemory<byte> compressed, Span<byte> output, string format, string what, CancellationToken cancellationToken = default)
    {
        using var reader = new ZlibReader(new ReadOnlyMemoryStream(compressed), ZlibReader.ReadTrailer(compressed.Span), output.Length, format, what);
        while (!output.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = Math.Min(InflateChunk, output.Length);
            reader.ReadExactly(output[..length]);
            output = output[length..];
        }

        reader.ReadEnd();
    }

    /// <summary>The Adler-32 checksum (RFC 1950 §8.2) of <paramref name="data"/>.</summary>
    public static uint Adler32(ReadOnlySpan<byte> data) => Adler32(1, data);

    /// <summary>Continues an Adler-32 checksum computed over earlier data (1 for none) with more data.</summary>
    public static uint Adler32(uint adler, ReadOnlySpan<byte> data)
    {
        const int MinVectorData = 1024; // compiling the vector method takes longer than summing the bytes of an icon
        const int MaxBlock = 5552; // largest n for which 255n(n+1)/2 + (n+1)(AdlerModulus-1) fits in 32 bits
        uint a = adler & 0xFFFF;
        uint b = adler >> 16;
        if (Vector128.IsHardwareAccelerated && data.Length >= MinVectorData)
        {
            int vectors = data.Length & ~(Vector128<byte>.Count - 1);
            AddVectors(ref a, ref b, data[..vectors]);
            data = data[vectors..];
        }

        while (!data.IsEmpty)
        {
            int n = Math.Min(MaxBlock, data.Length);
            foreach (byte value in data[..n])
            {
                a += value;
                b += a;
            }

            a %= AdlerModulus;
            b %= AdlerModulus;
            data = data[n..];
        }

        return (b << 16) | a;
    }

    private const uint AdlerModulus = 65521;

    /// <summary>
    /// Adds whole 16-byte vectors to the two sums of an Adler-32 checksum. Byte k of a vector counts 16 - k times in the
    /// second sum, plus 16 times for every later vector.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AddVectors(ref uint a, ref uint b, ReadOnlySpan<byte> data)
    {
        const int MaxBlock = 2048; // 128 vectors: two column sums of up to 128 * 255 each still add up to 16 bits
        while (!data.IsEmpty)
        {
            int n = Math.Min(MaxBlock, data.Length);
            Vector128<ushort> lower = default; // sums of each of the first eight columns
            Vector128<ushort> upper = default;
            Vector128<uint> earlier = default; // for each vector, the sum of the ones before it (split over four lanes)
            for (int i = 0; i < n; i += Vector128<byte>.Count)
            {
                Vector128<ushort> columns = lower + upper;
                earlier += Vector128.WidenLower(columns) + Vector128.WidenUpper(columns);
                Vector128<byte> bytes = Vector128.Create(data[i..]);
                lower += Vector128.WidenLower(bytes);
                upper += Vector128.WidenUpper(bytes);
            }

            Vector128<uint> weighted =
                (Vector128.WidenLower(lower) * Vector128.Create(16u, 15, 14, 13))
                + (Vector128.WidenUpper(lower) * Vector128.Create(12u, 11, 10, 9))
                + (Vector128.WidenLower(upper) * Vector128.Create(8u, 7, 6, 5))
                + (Vector128.WidenUpper(upper) * Vector128.Create(4u, 3, 2, 1));
            Vector128<ushort> all = lower + upper;
            b = (b + ((uint)n * a) + (16 * Vector128.Sum(earlier)) + Vector128.Sum(weighted)) % AdlerModulus;
            a = (a + Vector128.Sum(Vector128.WidenLower(all) + Vector128.WidenUpper(all))) % AdlerModulus;
            data = data[n..];
        }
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
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Attaches a decoded ICC profile to a freshly decoded (so owned) image whose source samples have the color family
    /// of its pixel format (see <see cref="AttachIccProfile(RasterImage, byte[], bool)"/>).
    /// </summary>
    public static RasterImage AttachIccProfile(RasterImage image, byte[]? profile) =>
        AttachIccProfile(image, profile, sourceGray: image.Format.IsGrayFamily());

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

    /// <summary>Compresses <paramref name="data"/> as a zlib stream, checking for cancellation between chunks.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static byte[] ZlibCompress(ReadOnlySpan<byte> data, CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            while (!data.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = Math.Min(DeflateChunk, data.Length);
                zlib.Write(data[..length]);
                data = data[length..];
            }
        }

        return output.ToArray();
    }

    /// <summary>Reverses TIFF Predictor 2 (horizontal differencing) in place on one 8-bit or 16-bit big-endian row.</summary>
    public static void UndoHorizontalDifferencing(Span<byte> row, int samplesPerPixel, int bitsPerSample)
    {
        if (bitsPerSample == 8)
        {
            for (int i = samplesPerPixel; i < row.Length; i++)
            {
                row[i] += row[i - samplesPerPixel];
            }
        }
        else
        {
            int byteStride = samplesPerPixel * 2;
            for (int i = byteStride; i + 1 < row.Length; i += 2)
            {
                int value = BinaryPrimitives.ReadUInt16BigEndian(row[i..]) + BinaryPrimitives.ReadUInt16BigEndian(row[(i - byteStride)..]);
                BinaryPrimitives.WriteUInt16BigEndian(row[i..], (ushort)value);
            }
        }
    }

    /// <summary>Validates that <see cref="DecodeOptions.StartPage"/> and <see cref="DecodeOptions.PageCount"/> are not negative.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Either value is negative.</exception>
    public static void ValidatePageRange(DecodeOptions? options)
    {
        if (options is not null && (options.StartPage < 0 || options.PageCount < 0))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }
    }

    /// <summary>
    /// Validates the page range of <paramref name="options"/> against a multi-page document with <paramref name="totalPages"/>
    /// pages and returns the starting index and clamped page count.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The range is negative or starts after the last page.</exception>
    public static (int Start, int Count) ResolvePageRange(DecodeOptions options, int totalPages)
    {
        ValidatePageRange(options);
        int start = options.StartPage ?? 0;
        if (start >= totalPages)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page ({totalPages} pages).");
        }

        int count = Math.Min(options.PageCount ?? int.MaxValue, totalPages - start);
        return (start, count);
    }

    /// <summary>
    /// Validates the page range of <paramref name="options"/> for a single-image format (PNG, JPEG, BMP), the same way
    /// the multi-page TIFF and PDF codecs do: <c>StartPage</c> and <c>PageCount</c> must not be negative, and the only
    /// page is page 0.
    /// </summary>
    /// <returns>
    /// True when the page is requested; false for <c>PageCount = 0</c>, in which case the caller returns an empty document
    /// without reading the input or decoding any pixel data.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The range is negative or starts after the only page.</exception>
    public static bool IsSinglePageRequested(DecodeOptions? options)
    {
        if (options is null)
        {
            return true;
        }

        ValidatePageRange(options);
        int start = options.StartPage ?? 0;
        if (start >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page (1 page).");
        }

        return options.PageCount != 0;
    }

    /// <summary>Returns the first page of a document as a raster, for single-image encoders.</summary>
    public static RasterImage RenderFirstPage(Document document, double dpi, string format, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.PageCount == 0)
        {
            throw new ArgumentException($"{format}: the document has no pages to encode", nameof(document));
        }

        return document.Pages[0].RenderToRaster(dpi, cancellationToken);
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
