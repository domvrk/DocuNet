namespace DocuNet.Core.Internal;

/// <summary>
/// Format-specific settings and exception factories for <see cref="WindowedByteSource"/>.
/// </summary>
internal sealed class WindowedByteSourceProfile
{
    /// <summary>Short format name used in diagnostic messages (e.g. <c>"TIFF"</c>, <c>"PDF"</c>).</summary>
    public required string FormatName { get; init; }

    /// <summary>Filename prefix for spilled temporary files (e.g. <c>"docunet-tiff-"</c>, <c>"docunet-pdf-"</c>).</summary>
    public required string TempFilePrefix { get; init; }

    /// <summary>Creates the exception thrown when the input exceeds the byte budget.</summary>
    public required Func<long?, long, Exception> CreateLimitExceededException { get; init; }

    /// <summary>Creates the exception thrown when a read lies outside the source bounds.</summary>
    public required Func<long, int, Exception> CreateOutOfRangeException { get; init; }

    /// <summary>Creates the exception thrown when the underlying stream ends before the requested bytes are read.</summary>
    public required Func<long, EndOfStreamException, Exception> CreateUnexpectedEndException { get; init; }
}

/// <summary>
/// Random access to the bytes of a stream without loading it whole: positions are relative to where the data starts in
/// the underlying stream.
/// </summary>
/// <remarks>
/// <para>
/// A seekable input is read in place (from its position when opening started) and is never disposed here: the caller
/// keeps owning it and must keep it open while the source is used. (The asynchronous <see cref="OpenAsync"/> reads only
/// an exact <see cref="MemoryStream"/> or <see cref="FileStream"/> in place, and copies any other stream.) A
/// non-seekable input is copied first: into memory up to <see cref="SpillThresholdBytes"/>, and beyond that into a
/// temporary file opened with <see cref="FileOptions.DeleteOnClose"/> (owner-only on Unix); that copy is owned and
/// released by <see cref="Dispose"/>.
/// </para>
/// <para>
/// Small reads go through a 64 KiB window so that walking tables or headers does not issue one stream read per field.
/// The class is not thread-safe; callers that allow concurrent access must serialise calls externally.
/// </para>
/// </remarks>
internal sealed class WindowedByteSource : IDisposable
{
    /// <summary>The largest non-seekable input kept in memory before spilling to a temporary file (4 MiB).</summary>
    internal const int SpillThresholdBytes = 4 * 1024 * 1024;

    private const int WindowSize = 64 * 1024;
    private const int CopyChunkSize = 81920;

    private readonly WindowedByteSourceProfile _profile;
    private readonly long _origin;
    private Stream? _stream;
    private byte[]? _window;
    private long _windowStart;
    private int _windowLength;
    private bool _disposed;

    private WindowedByteSource(Stream stream, long origin, long length, bool ownsStream, WindowedByteSourceProfile profile)
    {
        _stream = stream;
        _origin = origin;
        Length = length;
        OwnsStream = ownsStream;
        _profile = profile;
        if (ownsStream && stream is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> buffer))
        {
            InMemory = buffer.Slice(0, (int)length);
        }
    }

    /// <summary>The length of the data in bytes.</summary>
    public long Length { get; }

    /// <summary>True when the bytes are a copy held by this source (the input was copied rather than read in place).</summary>
    public bool OwnsStream { get; }

    /// <summary>The whole data, when it lives in an owned in-memory buffer.</summary>
    public ArraySegment<byte> InMemory { get; private set; }

    /// <summary>True when the data was spilled to a temporary file.</summary>
    public bool IsFileBacked => OwnsStream && _stream is FileStream;

    /// <summary>The temporary file's path, when <see cref="IsFileBacked"/> (for tests).</summary>
    public string? TempFilePath => IsFileBacked ? ((FileStream)_stream!).Name : null;

    /// <summary>True once disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Opens <paramref name="input"/>: in place when it is seekable, otherwise by copying it (memory, then a temporary
    /// file). Either way the input must not exceed <paramref name="maxBytes"/>.
    /// </summary>
    public static WindowedByteSource Open(
        Stream input,
        long maxBytes,
        WindowedByteSourceProfile profile,
        Action<string>? onTempFileCreated = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentNullException.ThrowIfNull(profile);
        if (input.CanSeek)
        {
            long origin = input.Position;
            long remaining = CheckSeekableRemaining(input, maxBytes, profile);
            return new WindowedByteSource(input, origin, remaining, ownsStream: false, profile);
        }

        return Spill(input, maxBytes, profile, onTempFileCreated);
    }

    /// <summary>
    /// Asynchronously opens <paramref name="input"/>. Only an exact <see cref="MemoryStream"/> or
    /// <see cref="FileStream"/> (not a subclass, which may forbid synchronous reads; local streams whose synchronous
    /// reads are cheap and always allowed) is read in place, as by <see cref="Open"/>. Any other input, seekable or not,
    /// is copied with asynchronous I/O only: <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> from the
    /// input, into memory up to <see cref="SpillThresholdBytes"/> and beyond that into an asynchronous temporary file.
    /// If the copy fails or is cancelled, the partial copy (and its temporary file) is released before the exception
    /// propagates.
    /// </summary>
    public static async ValueTask<WindowedByteSource> OpenAsync(
        Stream input,
        long maxBytes,
        WindowedByteSourceProfile profile,
        CancellationToken cancellationToken,
        Action<string>? onTempFileCreated = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ArgumentNullException.ThrowIfNull(profile);
        cancellationToken.ThrowIfCancellationRequested();
        if ((input.GetType() == typeof(MemoryStream) || input.GetType() == typeof(FileStream)) && input.CanSeek)
        {
            return Open(input, maxBytes, profile, onTempFileCreated);
        }

        if (input.CanSeek)
        {
            CheckSeekableRemaining(input, maxBytes, profile);
        }

        Stream copy = new MemoryStream();
        try
        {
            byte[] chunk = new byte[CopyChunkSize];
            long total = 0;
            while (true)
            {
                // Ask for at most one byte past the remaining budget (to detect a longer input); the budget is compared
                // before it is added to, so the total never overflows even for a limit of long.MaxValue.
                long budget = maxBytes - total;
                int toRead = budget >= chunk.Length ? chunk.Length : (int)(budget + 1);
                int read = await input.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (read > budget)
                {
                    throw profile.CreateLimitExceededException(null, maxBytes);
                }

                total += read;
                if (copy is MemoryStream memory && total > SpillThresholdBytes)
                {
                    copy = CreateTempFile(profile.TempFilePrefix, asynchronous: true, onTempFileCreated);
                    await copy.WriteAsync(memory.GetBuffer().AsMemory(0, (int)memory.Length), cancellationToken).ConfigureAwait(false);
                    await memory.DisposeAsync().ConfigureAwait(false);
                }

                await copy.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
            return new WindowedByteSource(copy, origin: 0, total, ownsStream: true, profile);
        }
        catch
        {
            await copy.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The bytes left in a seekable <paramref name="input"/>, rejected when over <paramref name="maxBytes"/>.</summary>
    private static long CheckSeekableRemaining(Stream input, long maxBytes, WindowedByteSourceProfile profile)
    {
        long remaining = Math.Max(0, input.Length - input.Position);
        if (remaining > maxBytes)
        {
            throw profile.CreateLimitExceededException(remaining, maxBytes);
        }

        return remaining;
    }

    /// <summary>Copies a non-seekable input into an owned memory buffer, moving to a temporary file past the threshold.</summary>
    private static WindowedByteSource Spill(
        Stream input,
        long maxBytes,
        WindowedByteSourceProfile profile,
        Action<string>? onTempFileCreated)
    {
        Stream copy = new MemoryStream();
        try
        {
            byte[] chunk = new byte[CopyChunkSize];
            long total = 0;
            while (true)
            {
                // Ask for at most one byte past the remaining budget (to detect a longer input); the budget is compared
                // before it is added to, so the total never overflows even for a limit of long.MaxValue.
                long budget = maxBytes - total;
                int toRead = budget >= chunk.Length ? chunk.Length : (int)(budget + 1);
                int read = input.Read(chunk, 0, toRead);
                if (read <= 0)
                {
                    break;
                }

                if (read > budget)
                {
                    throw profile.CreateLimitExceededException(null, maxBytes);
                }

                total += read;

                // Checked before writing, so the in-memory copy never grows past the threshold.
                if (copy is MemoryStream memory && total > SpillThresholdBytes)
                {
                    copy = CreateTempFile(profile.TempFilePrefix, asynchronous: false, onTempFileCreated);
                    memory.Position = 0;
                    memory.CopyTo(copy);
                    memory.Dispose();
                }

                copy.Write(chunk, 0, read);
            }

            copy.Flush();
            return new WindowedByteSource(copy, origin: 0, total, ownsStream: true, profile);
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
    internal static FileStream CreateTempFile(string tempFilePrefix, bool asynchronous, Action<string>? onTempFileCreated = null)
    {
        string path = Path.Combine(Path.GetTempPath(), tempFilePrefix + Path.GetRandomFileName() + ".tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            BufferSize = CopyChunkSize,
            Options = FileOptions.DeleteOnClose | FileOptions.RandomAccess | (asynchronous ? FileOptions.Asynchronous : FileOptions.None),
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        var stream = new FileStream(path, options);
        try
        {
            onTempFileCreated?.Invoke(path);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        return stream;
    }

    /// <summary>
    /// Fails once disposed, or when the caller's (not owned) seekable input has been closed, so that using the source
    /// after closing its input fails consistently rather than only when a read misses the cached window.
    /// </summary>
    public void EnsureReadable(object? disposedTarget = null)
    {
        Stream? stream = _stream;
        ObjectDisposedException.ThrowIf(_disposed || stream is null, disposedTarget ?? this);
        if (!stream.CanRead)
        {
            throw new ObjectDisposedException(
                stream.GetType().FullName,
                $"The {_profile.FormatName} input stream was closed; a seekable input is read in place and must stay open until the document is disposed.");
        }
    }

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>.</summary>
    public void Read(long position, Span<byte> destination, object? disposedTarget = null)
    {
        if (!TryReadDirect(position, destination, disposedTarget))
        {
            return;
        }

        if (destination.Length >= WindowSize)
        {
            ReadFromStream(position, destination, disposedTarget);
            return;
        }

        if (_window is null || position < _windowStart || position + destination.Length > _windowStart + _windowLength)
        {
            _window ??= new byte[WindowSize];
            int length = (int)Math.Min(WindowSize, Length - position);

            // Invalidate first: if the refill fails part-way, the window holds a mix of old and new bytes and must
            // not be served again.
            _windowLength = 0;
            ReadFromStream(position, _window.AsSpan(0, length), disposedTarget);
            _windowStart = position;
            _windowLength = length;
        }

        _window.AsSpan((int)(position - _windowStart), destination.Length).CopyTo(destination);
    }

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> without going through
    /// (or disturbing) the cached window.
    /// </summary>
    public void ReadUncached(long position, Span<byte> destination, object? disposedTarget = null)
    {
        if (TryReadDirect(position, destination, disposedTarget))
        {
            ReadFromStream(position, destination, disposedTarget);
        }
    }

    /// <summary>
    /// Returns <paramref name="length"/> bytes at <paramref name="position"/>: a slice of the in-memory file when
    /// possible (no copy), otherwise the bytes read into <paramref name="scratch"/> (grown as needed).
    /// </summary>
    public ReadOnlyMemory<byte> GetBytes(long position, int length, ref byte[]? scratch, object? disposedTarget = null)
    {
        if (InMemory.Array is not null)
        {
            ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this);
            if (position < 0 || position > Length || length > Length - position)
            {
                throw _profile.CreateOutOfRangeException(position, length);
            }

            return InMemory.AsMemory((int)position, length);
        }

        if (scratch is null || scratch.Length < length)
        {
            scratch = new byte[Math.Max(length, 4096)];
        }

        Read(position, scratch.AsSpan(0, length), disposedTarget);
        return scratch.AsMemory(0, length);
    }

    /// <summary>
    /// Validates a read and serves it when it needs no stream access (empty, or the file is in memory); returns true
    /// when the caller still has to read it from the stream.
    /// </summary>
    private bool TryReadDirect(long position, Span<byte> destination, object? disposedTarget)
    {
        ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this);
        if (position < 0 || position > Length || destination.Length > Length - position)
        {
            throw _profile.CreateOutOfRangeException(position, destination.Length);
        }

        if (destination.IsEmpty)
        {
            return false;
        }

        if (InMemory.Array is not null)
        {
            InMemory.AsSpan((int)position, destination.Length).CopyTo(destination);
            return false;
        }

        return true;
    }

    private void ReadFromStream(long position, Span<byte> destination, object? disposedTarget)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this);
            Stream stream = _stream!;
            stream.Position = _origin + position;
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException ex)
        {
            throw _profile.CreateUnexpectedEndException(position + destination.Length, ex);
        }
    }

    /// <summary>Releases the owned copy (closing and deleting a temporary file) and drops the caller's stream. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _window = null;
        _windowLength = 0;
        InMemory = default; // drop the in-memory copy and the caller's stream so a disposed document retains neither
        Stream? stream = _stream;
        _stream = null;
        if (OwnsStream)
        {
            stream?.Dispose();
        }
    }
}
