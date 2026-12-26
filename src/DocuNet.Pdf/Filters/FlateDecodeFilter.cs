using System.IO.Compression;
using System.Runtime.InteropServices;
using DocuNet.Imaging.Internal;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// <c>/FlateDecode</c> (§7.4.4): zlib/deflate compression (RFC 1950/1951), optionally combined with a
/// PNG or TIFF predictor (see <see cref="PdfPredictor"/>).
/// </summary>
/// <remarks>
/// <para>
/// Some writers omit the 2-byte zlib header and store raw deflate data; that is detected from the header itself
/// (a valid zlib header is never treated as raw deflate).
/// </para>
/// <para>
/// Real-world content streams are often slightly damaged (truncated, bad Adler-32 checksum). In lenient mode the
/// decoder keeps whatever it inflated before the error; in strict mode (<see cref="PdfFilterContext.Strict"/>,
/// used for structural streams) any decompression error throws, except that a lenient document accepts an object stream
/// whose data is complete and only fails its checksum.
/// </para>
/// </remarks>
public sealed class FlateDecodeFilter : IPdfStreamFilter
{
    private const string FilterName = "FlateDecode";

    /// <summary>
    /// The largest expansion for which a declared output size is allocated before anything is inflated. Deflate can reach
    /// 1032:1, but trusting that would let a small stream with huge declared dimensions claim a huge array up front.
    /// </summary>
    private const long MaxTrustedExpansion = 32;

    /// <summary>A declared output size up to this is allocated up front however small the input is.</summary>
    private const long AlwaysTrustedBytes = 64 * 1024;

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes leniently with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context) =>
        PdfPredictor.Decode(
            Inflate(input, context with { ExpectedDecodedBytes = PdfPredictor.GetEncodedLength(context.ExpectedDecodedBytes, decodeParms) }),
            decodeParms,
            lenient: !context.Strict);

    /// <summary>Inflates zlib data, or raw deflate data when the zlib header is missing.</summary>
    /// <exception cref="PdfFilterException">The data is corrupt or exceeds the output budget.</exception>
    public static byte[] Inflate(ReadOnlyMemory<byte> input, PdfFilterContext context = default)
    {
        if (input.IsEmpty)
        {
            return [];
        }

        bool rawDeflate = !HasZlibHeader(input.Span);
        if (context.Strict && rawDeflate)
        {
            throw new PdfFilterException("FlateDecode: data is missing a valid zlib header");
        }

        if (context is { Strict: true, TolerateChecksum: true })
        {
            return InflateIgnoringChecksum(input, context);
        }

        using var source = AsStream(input);
        using PdfOutputBuffer output = CreateOutput(input.Length, context);
        try
        {
            using Stream inflater = rawDeflate
                ? new DeflateStream(source, CompressionMode.Decompress)
                : new ZLibStream(source, CompressionMode.Decompress);

            // Copy in small chunks: the budget is checked before each write, and on a corrupt tail everything
            // decoded so far is still available for lenient recovery.
            Span<byte> buffer = stackalloc byte[4096];
            int read;
            while ((read = inflater.Read(buffer)) > 0)
            {
                output.Add(buffer[..read]);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // IOException: System.IO.Compression.ZLibException (e.g. Z_NEED_DICT for a zlib header with FDICT set).
            if (context.Strict || output.Count == 0)
            {
                throw new PdfFilterException($"FlateDecode: data is not valid {(rawDeflate ? "deflate" : "zlib")} data", ex);
            }

            // Lenient: truncated or checksum-damaged stream, keep the data recovered before the error.
        }

        byte[] result = output.ToArray();

        // In strict mode, verify the RFC 1950 4-byte Adler-32 trailer is present and matches.
        // (.NET's ZLibStream can return 0 on EOF when the trailing checksum bytes are truncated.)
        if (context.Strict)
        {
            VerifyZlibAdler32(input.Span, result);
        }

        return result;
    }

    /// <summary>
    /// Inflates zlib data that must be complete, up to the end of its last deflate block, but may have a wrong or missing
    /// checksum after it (noted in the context's meter).
    /// </summary>
    private static byte[] InflateIgnoringChecksum(ReadOnlyMemory<byte> input, PdfFilterContext context)
    {
        const int HeaderBytes = 2;
        const int PresetDictionaryFlag = 0x20;
        if ((input.Span[1] & PresetDictionaryFlag) != 0)
        {
            throw new PdfFilterException("FlateDecode: zlib data with a preset dictionary is not supported");
        }

        using var source = new EndTrackingStream(AsStream(input[HeaderBytes..]));
        using PdfOutputBuffer output = CreateOutput(input.Length, context);
        try
        {
            using var inflater = new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> buffer = stackalloc byte[4096];
            int read;
            while ((read = inflater.Read(buffer)) > 0)
            {
                output.Add(buffer[..read]);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            throw new PdfFilterException("FlateDecode: data is not valid zlib data", ex);
        }

        // The inflater asks for more input for as long as it has not seen the end of the last block, so having been told
        // that there is none means that the data is cut off.
        if (source.EndReached)
        {
            throw new PdfFilterException("FlateDecode: zlib stream is truncated");
        }

        byte[] result = output.ToArray();
        if (!HasValidAdler32(input.Span, result, out _))
        {
            context.Meter?.ReportChecksumMismatch();
        }

        return result;
    }

    /// <summary>
    /// An output buffer of the expected size when the caller knows it. A size out of proportion to the input (a truncated
    /// or extremely compressible stream, or a hostile dictionary) is not allocated up front; the output then grows with
    /// the data that is really there.
    /// </summary>
    private static PdfOutputBuffer CreateOutput(int inputLength, PdfFilterContext context)
    {
        long expected = context.ExpectedDecodedBytes;
        long trusted = Math.Max(AlwaysTrustedBytes, inputLength * MaxTrustedExpansion);
        return new PdfOutputBuffer(
            context, FilterName, estimatedLength: inputLength * 3L, knownLength: expected <= trusted ? expected : 0);
    }

    private static void VerifyZlibAdler32(ReadOnlySpan<byte> zlibInput, ReadOnlySpan<byte> decoded)
    {
        if (HasValidAdler32(zlibInput, decoded, out bool truncated))
        {
            return;
        }

        throw new PdfFilterException(truncated
            ? "FlateDecode: zlib stream is truncated (missing Adler-32 trailer)"
            : "FlateDecode: zlib Adler-32 checksum mismatch or truncated trailer");
    }

    private static bool HasValidAdler32(ReadOnlySpan<byte> zlibInput, ReadOnlySpan<byte> decoded, out bool truncated)
    {
        truncated = false;

        // Minimum valid zlib stream is 2-byte header + 4-byte Adler-32 trailer (+ at least 2 bytes deflate).
        uint actual = ImageIO.Adler32(decoded);

        // The exact last four bytes first: a valid checksum may itself end in a byte that looks like whitespace.
        if (TrailerMatches(zlibInput, actual))
        {
            return true;
        }

        // Some writers count end-of-line bytes after the data in /Length; retry without them, one byte at a time
        // (the checksum itself may end in such a byte, so trimming greedily could cut into it).
        ReadOnlySpan<byte> trimmed = zlibInput;
        while (trimmed.Length > 0 && trimmed[^1] is (byte)'\r' or (byte)'\n' or (byte)' ')
        {
            trimmed = trimmed[..^1];
            if (TrailerMatches(trimmed, actual))
            {
                return true;
            }
        }

        truncated = trimmed.Length < 6;
        return false;
    }

    private static bool TrailerMatches(ReadOnlySpan<byte> zlibInput, uint adler32) =>
        zlibInput.Length >= 6
        && (((uint)zlibInput[^4] << 24) | ((uint)zlibInput[^3] << 16) | ((uint)zlibInput[^2] << 8) | zlibInput[^1]) == adler32;

    /// <summary>
    /// True if the data starts with a valid zlib header (RFC 1950): compression method 8 (deflate), a window of at
    /// most 32 KiB, and a header checksum that makes <c>CMF * 256 + FLG</c> a multiple of 31.
    /// </summary>
    private static bool HasZlibHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 2
        && (data[0] & 0x0F) == 8
        && (data[0] >> 4) <= 7
        && ((data[0] << 8) | data[1]) % 31 == 0;

    private static MemoryStream AsStream(ReadOnlyMemory<byte> input) =>
        MemoryMarshal.TryGetArray(input, out ArraySegment<byte> segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(input.ToArray(), writable: false);

    /// <summary>A read-only view of a stream that remembers whether a reader ran into its end.</summary>
    private sealed class EndTrackingStream(MemoryStream inner) : Stream
    {
        /// <summary>True once a read returned no data because the stream was exhausted.</summary>
        public bool EndReached { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            EndReached |= read == 0 && buffer.Length > 0;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
            // Nothing is ever written.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
