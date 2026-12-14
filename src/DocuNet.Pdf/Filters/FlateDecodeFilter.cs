using System.IO.Compression;
using System.Runtime.InteropServices;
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
/// used for structural streams) any decompression error throws.
/// </para>
/// </remarks>
public sealed class FlateDecodeFilter : IPdfStreamFilter
{
    private const string FilterName = "FlateDecode";

    /// <inheritdoc />
    public string Name => FilterName;

    /// <summary>Decodes leniently with the default output budget.</summary>
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms) =>
        Decode(input, decodeParms, PdfFilterContext.Default);

    /// <inheritdoc />
    public byte[] Decode(ReadOnlyMemory<byte> input, PdfDictionary? decodeParms, PdfFilterContext context) =>
        PdfPredictor.Decode(Inflate(input, context), decodeParms, lenient: !context.Strict);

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
        using var source = AsStream(input);
        var output = new PdfOutputBuffer(context, FilterName, input.Length * 3L);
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
        if (context.Strict && !rawDeflate)
        {
            VerifyZlibAdler32(input.Span, result);
        }

        return result;
    }

    private static void VerifyZlibAdler32(ReadOnlySpan<byte> zlibInput, ReadOnlySpan<byte> decoded)
    {
        // Minimum valid zlib stream is 2-byte header + 4-byte Adler-32 trailer (+ at least 2 bytes deflate).
        const uint ModAdler = 65521;
        uint s1 = 1;
        uint s2 = 0;
        foreach (byte b in decoded)
        {
            s1 = (s1 + b) % ModAdler;
            s2 = (s2 + s1) % ModAdler;
        }

        uint actual = (s2 << 16) | s1;

        // The exact last four bytes first: a valid checksum may itself end in a byte that looks like whitespace.
        if (TrailerMatches(zlibInput, actual))
        {
            return;
        }

        // Some writers count end-of-line bytes after the data in /Length; retry without them, one byte at a time
        // (the checksum itself may end in such a byte, so trimming greedily could cut into it).
        ReadOnlySpan<byte> trimmed = zlibInput;
        while (trimmed.Length > 0 && trimmed[^1] is (byte)'\r' or (byte)'\n' or (byte)' ')
        {
            trimmed = trimmed[..^1];
            if (TrailerMatches(trimmed, actual))
            {
                return;
            }
        }

        if (trimmed.Length < 6)
        {
            throw new PdfFilterException("FlateDecode: zlib stream is truncated (missing Adler-32 trailer)");
        }

        throw new PdfFilterException("FlateDecode: zlib Adler-32 checksum mismatch or truncated trailer");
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
}
