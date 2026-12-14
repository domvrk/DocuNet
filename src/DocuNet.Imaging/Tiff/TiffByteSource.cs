namespace DocuNet.Imaging.Tiff;

/// <summary>
/// Random access to the bytes of a TIFF file without loading it whole: positions are relative to where the file
/// starts in the underlying stream.
/// </summary>
/// <remarks>
/// <para>
/// A seekable input is read in place (from its position when decoding started) and is never disposed here: the
/// caller keeps owning it and must keep it open while pages are rendered. A non-seekable input is copied first:
/// into memory up to <see cref="SpillThresholdBytes"/>, and beyond that into a temporary file opened with
/// <see cref="FileOptions.DeleteOnClose"/>; that copy is owned and released by <see cref="Dispose"/>.
/// </para>
/// <para>
/// Small reads (IFD entries, tag values) go through a 64 KiB window so that walking a directory does not issue one
/// stream read per field. The class is not thread-safe; <see cref="TiffDecoder"/> serialises access with a lock.
/// </para>
/// </remarks>
internal sealed class TiffByteSource : IDisposable
{
    /// <summary>The largest non-seekable input kept in memory before spilling to a temporary file (4 MiB).</summary>
    internal const int SpillThresholdBytes = 4 * 1024 * 1024;

    private const int WindowSize = 64 * 1024;
    private const int CopyChunkSize = 81920;

    private Stream? _stream;
    private readonly long _origin;
    private readonly bool _ownsStream;

    /// <summary>The whole file when it lives in an owned in-memory buffer: then reads are plain copies.</summary>
    private ArraySegment<byte> _memory;

    private byte[]? _window;
    private long _windowStart;
    private int _windowLength;
    private bool _disposed;

    private TiffByteSource(Stream stream, long origin, long length, bool ownsStream)
    {
        _stream = stream;
        _origin = origin;
        Length = length;
        _ownsStream = ownsStream;
        if (ownsStream && stream is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> buffer))
        {
            _memory = buffer.Slice(0, (int)length);
        }
    }

    /// <summary>The length of the TIFF file in bytes.</summary>
    public long Length { get; }

    /// <summary>True when the bytes are held by this source (a spilled copy of a non-seekable input).</summary>
    public bool OwnsStream => _ownsStream;

    /// <summary>True when the data was spilled to a temporary file.</summary>
    internal bool IsFileBacked => _stream is FileStream && _ownsStream;

    /// <summary>The underlying stream; throws once disposed.</summary>
    private Stream Stream
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _stream!;
        }
    }

    /// <summary>
    /// Opens <paramref name="input"/>: in place when it is seekable, otherwise by copying it (memory, then a temporary
    /// file). Either way the input must not exceed <see cref="ImageDecodeLimits.MaxInputBytes"/>.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the limit.</exception>
    public static TiffByteSource Open(Stream input, ImageDecodeLimits limits)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.CanSeek)
        {
            long origin = input.Position;
            long remaining = Math.Max(0, input.Length - origin);
            if (remaining > limits.MaxInputBytes)
            {
                throw ImageCodecException.LimitExceeded($"TIFF: input of {remaining} bytes exceeds the {limits.MaxInputBytes} byte limit");
            }

            return new TiffByteSource(input, origin, remaining, ownsStream: false);
        }

        return Spill(input, limits.MaxInputBytes);
    }

    /// <summary>Copies a non-seekable input into an owned memory buffer, moving to a temporary file past the threshold.</summary>
    private static TiffByteSource Spill(Stream input, long maxBytes)
    {
        Stream copy = new MemoryStream();
        try
        {
            byte[] chunk = new byte[CopyChunkSize];
            long total = 0;
            while (true)
            {
                // Ask for at most one byte past the limit (to detect a longer input) without overflowing when the
                // limit is long.MaxValue.
                long remaining = maxBytes - total;
                int toRead = remaining >= chunk.Length ? chunk.Length : (int)(remaining + 1);
                int read = input.Read(chunk, 0, toRead);
                if (read <= 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw ImageCodecException.LimitExceeded($"TIFF: input exceeds the {maxBytes} byte limit");
                }

                // Checked before writing, so the in-memory copy never grows past the threshold.
                if (copy is MemoryStream memory && total > SpillThresholdBytes)
                {
                    copy = CreateTempFile();
                    memory.Position = 0;
                    memory.CopyTo(copy);
                    memory.Dispose();
                }

                copy.Write(chunk, 0, read);
            }

            copy.Flush();
            return new TiffByteSource(copy, origin: 0, total, ownsStream: true);
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    /// <summary>
    /// An exclusive, randomly named temporary file deleted by the OS when closed. On Unix it is created readable and
    /// writable by the current user only (0600), since the shared temporary directory is visible to other users.
    /// </summary>
    internal static FileStream CreateTempFile()
    {
        string path = Path.Combine(Path.GetTempPath(), "docunet-tiff-" + Path.GetRandomFileName() + ".tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = CopyChunkSize,
            Options = FileOptions.DeleteOnClose | FileOptions.RandomAccess,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    /// <summary>
    /// Fails when the caller's (not owned) input stream has been closed, so that rendering after closing it fails
    /// consistently rather than only once a read misses the cached window.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The source or the caller's stream is closed.</exception>
    public void EnsureReadable()
    {
        Stream stream = Stream;
        if (!stream.CanRead)
        {
            throw new ObjectDisposedException(
                stream.GetType().FullName,
                "The TIFF input stream was closed; a seekable input is read in place and must stay open until the document is disposed.");
        }
    }

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>.</summary>
    /// <exception cref="ImageCodecException">The range lies outside the file, or the stream ended early.</exception>
    public void Read(long position, Span<byte> destination)
    {
        if (!TryReadDirect(position, destination))
        {
            return;
        }

        if (destination.Length >= WindowSize)
        {
            ReadFromStream(position, destination);
            return;
        }

        if (_window is null || position < _windowStart || position + destination.Length > _windowStart + _windowLength)
        {
            _window ??= new byte[WindowSize];
            int length = (int)Math.Min(WindowSize, Length - position);

            // Invalidate first: if the refill fails part-way, the window holds a mix of old and new bytes and must
            // not be served again.
            _windowLength = 0;
            ReadFromStream(position, _window.AsSpan(0, length));
            _windowStart = position;
            _windowLength = length;
        }

        _window.AsSpan((int)(position - _windowStart), destination.Length).CopyTo(destination);
    }

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> without going through
    /// (or disturbing) the cached window: for batched reads of tables that are consumed alongside other data, such as
    /// a strip table read while the strips themselves stream through the window.
    /// </summary>
    /// <exception cref="ImageCodecException">The range lies outside the file, or the stream ended early.</exception>
    public void ReadUncached(long position, Span<byte> destination)
    {
        if (TryReadDirect(position, destination))
        {
            ReadFromStream(position, destination);
        }
    }

    /// <summary>
    /// Validates a read and serves it when it needs no stream access (empty, or the file is in memory); returns true
    /// when the caller still has to read it from the stream.
    /// </summary>
    private bool TryReadDirect(long position, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (position < 0 || position > Length || destination.Length > Length - position)
        {
            throw new ImageCodecException($"TIFF: read of {destination.Length} bytes at offset {position} lies outside the file");
        }

        if (destination.IsEmpty)
        {
            return false;
        }

        if (_memory.Array is not null)
        {
            _memory.AsSpan((int)position, destination.Length).CopyTo(destination);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns <paramref name="length"/> bytes at <paramref name="position"/>: a slice of the in-memory file when
    /// possible (no copy), otherwise the bytes read into <paramref name="scratch"/> (grown as needed).
    /// </summary>
    public ReadOnlyMemory<byte> GetBytes(long position, int length, ref byte[]? scratch)
    {
        if (_memory.Array is not null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (position < 0 || position > Length || length > Length - position)
            {
                throw new ImageCodecException($"TIFF: read of {length} bytes at offset {position} lies outside the file");
            }

            return _memory.AsMemory((int)position, length);
        }

        if (scratch is null || scratch.Length < length)
        {
            scratch = new byte[Math.Max(length, 4096)];
        }

        Read(position, scratch.AsSpan(0, length));
        return scratch.AsMemory(0, length);
    }

    private void ReadFromStream(long position, Span<byte> destination)
    {
        try
        {
            Stream stream = Stream;
            stream.Position = _origin + position;
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException ex)
        {
            throw new ImageCodecException($"TIFF: the input ended before offset {position + destination.Length}", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _window = null;
        _windowLength = 0;
        _memory = default; // drop the in-memory copy and the caller's stream so a disposed document retains neither
        Stream? stream = _stream;
        _stream = null;
        if (_ownsStream)
        {
            stream?.Dispose();
        }
    }
}
