using System.Buffers.Binary;
using System.IO.Compression;

namespace DocuNet.Imaging.Internal;

/// <summary>
/// Inflates a zlib stream of a known decompressed size piece by piece, and verifies that it ends there: no further
/// decompressed bytes may follow, and the trailing Adler-32 checksum must match the produced data.
/// </summary>
/// <remarks>
/// At most one byte beyond the expected size is ever inflated (to detect overlong data), so a decompression bomb costs
/// no more than the buffers its caller provides.
/// </remarks>
internal sealed class ZlibReader : IDisposable
{
    /// <summary>A two-byte header and the four-byte Adler-32 trailer.</summary>
    private const int MinStreamLength = 6;

    private readonly ZLibStream _inflater;
    private readonly uint _storedAdler;
    private readonly int _expected;
    private readonly string _format;
    private readonly string _what;
    private uint _adler = 1;
    private int _total;

    /// <param name="compressed">The zlib stream; disposed with the reader.</param>
    /// <param name="storedAdler">The last four bytes of the zlib stream (big-endian), its Adler-32 checksum.</param>
    /// <param name="expected">The decompressed size.</param>
    /// <param name="format">The file format, for error messages.</param>
    /// <param name="what">What the stream holds, for error messages.</param>
    /// <exception cref="ImageCodecException">The stream is too short to be a zlib stream.</exception>
    public ZlibReader(Stream compressed, uint storedAdler, int expected, string format, string what)
    {
        if (compressed.Length < MinStreamLength)
        {
            throw new ImageCodecException($"{format}: {what} is truncated (zlib stream too short)");
        }

        _inflater = new ZLibStream(compressed, CompressionMode.Decompress);
        _storedAdler = storedAdler;
        _expected = expected;
        _format = format;
        _what = what;
    }

    /// <summary>The checksum at the end of a zlib stream held in memory; 0 for a stream too short to have one.</summary>
    public static uint ReadTrailer(ReadOnlySpan<byte> compressed) =>
        compressed.Length < MinStreamLength ? 0 : BinaryPrimitives.ReadUInt32BigEndian(compressed[^4..]);

    /// <summary>Fills <paramref name="output"/> with the next decompressed bytes.</summary>
    /// <exception cref="ImageCodecException">The data is corrupt or truncated.</exception>
    public void ReadExactly(Span<byte> output)
    {
        Span<byte> rest = output;
        while (!rest.IsEmpty)
        {
            int read = Read(rest);
            if (read == 0)
            {
                throw new ImageCodecException($"{_format}: {_what} is truncated ({_total} of {_expected} bytes)");
            }

            _total += read;
            rest = rest[read..];
        }

        _adler = ImageIO.Adler32(_adler, output);
    }

    /// <summary>Checks the end of the stream, once all expected bytes were read.</summary>
    /// <exception cref="ImageCodecException">The data is overlong or fails its checksum.</exception>
    public void ReadEnd()
    {
        Span<byte> probe = stackalloc byte[1];
        if (Read(probe) != 0)
        {
            throw new ImageCodecException($"{_format}: {_what} holds more data than the expected {_expected} bytes");
        }

        if (_storedAdler != _adler)
        {
            throw new ImageCodecException($"{_format}: Adler-32 mismatch in {_what} (missing or corrupt zlib trailer)");
        }
    }

    public void Dispose() => _inflater.Dispose();

    private int Read(Span<byte> output)
    {
        try
        {
            return _inflater.Read(output);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // IOException: System.IO.Compression.ZLibException (e.g. Z_NEED_DICT for a zlib header with FDICT set).
            throw new ImageCodecException($"{_format}: corrupt deflate data in {_what} ({ex.Message})", ex);
        }
    }
}
