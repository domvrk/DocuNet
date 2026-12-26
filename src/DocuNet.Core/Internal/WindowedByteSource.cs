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
/// Small reads go through <see cref="StreamBlocks"/>, which all readers share, so that neither walking tables or headers
/// nor going back and forth between them and the data issues one stream read each time. Several threads may read at the
/// same time: a lock is held while the blocks and the stream are used, and each stream read is complete before the next
/// starts. A thread that reads through a <see cref="Window"/> of its own has a copy of the block it used last, and does not
/// wait for the others while it stays inside that. <see cref="Dispose"/> must not overlap a read on another thread.
/// </para>
/// </remarks>
internal sealed class WindowedByteSource : IDisposable
{
    /// <summary>The largest non-seekable input kept in memory before spilling to a temporary file (4 MiB).</summary>
    internal const int SpillThresholdBytes = 4 * 1024 * 1024;

    private const int CopyChunkSize = 81920;

    private readonly WindowedByteSourceProfile _profile;
    private readonly long _origin;

    /// <summary>Held while <see cref="_stream"/>, whose position all readers share, or <see cref="_blocks"/> are used.</summary>
    private readonly Lock _streamLock = new();

    /// <summary>What was read from the stream last, unless the data is in memory.</summary>
    private readonly StreamBlocks? _blocks;
    private Stream? _stream;
    private volatile bool _stopped;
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
            return;
        }

        _blocks = new StreamBlocks(ReadFromStream, length);
    }

    /// <summary>The length of the data in bytes.</summary>
    public long Length { get; }

    /// <summary>True when the bytes are a copy held by this source (the input was copied rather than read in place).</summary>
    public bool OwnsStream { get; }

    /// <summary>The whole data, when it lives in an owned in-memory buffer.</summary>
    public ArraySegment<byte> InMemory { get; private set; }

    /// <summary>True when the data was spilled to a temporary file.</summary>
    public bool IsFileBacked => OwnsStream && _stream is FileStream;

    /// <summary>True when reading may call code of the application: the caller's stream is neither a <see cref="MemoryStream"/> nor a <see cref="FileStream"/>.</summary>
    public bool ReadsCustomStream =>
        !OwnsStream && _stream is { } stream && stream.GetType() != typeof(MemoryStream) && stream.GetType() != typeof(FileStream);

    /// <summary>The temporary file's path, when <see cref="IsFileBacked"/> (for tests).</summary>
    public string? TempFilePath => IsFileBacked ? ((FileStream)_stream!).Name : null;

    /// <summary>A window for the thread that opened the source.</summary>
    public Window DefaultWindow { get; } = new();

    /// <summary>
    /// True while the calling thread is inside a call to the underlying stream, so only for code that stream runs itself.
    /// (The lock is also held to look at the blocks, but nothing else is called then.)
    /// </summary>
    public bool IsReadingOnCurrentThread => _streamLock.IsHeldByCurrentThread;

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
    public void EnsureReadable(object? disposedTarget = null, bool serializeStreamAccess = false)
    {
        if (serializeStreamAccess)
        {
            using Lock.Scope scope = _streamLock.EnterScope();
            EnsureReadableCore(disposedTarget);
            return;
        }

        EnsureReadableCore(disposedTarget);
    }

    private void EnsureReadableCore(object? disposedTarget)
    {
        Stream stream = GetStream(disposedTarget);
        if (!stream.CanRead)
        {
            throw new ObjectDisposedException(
                stream.GetType().FullName,
                $"The {_profile.FormatName} input stream was closed; a seekable input is read in place and must stay open until the document is disposed.");
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>. The stream has to be readable
    /// for a block from there on, or to its end.
    /// </summary>
    public void Read(long position, Span<byte> destination, object? disposedTarget = null)
    {
        if (TryReadDirect(position, destination, disposedTarget))
        {
            ReadBlocks(position, destination, LookAheadEnd(position, destination.Length), null, disposedTarget);
        }
    }

    /// <summary>
    /// Reads as <see cref="Read(long, Span{byte}, object?)"/> does, through <paramref name="window"/>, which no other thread may
    /// be using.
    /// </summary>
    public void Read(long position, Span<byte> destination, Window window, object? disposedTarget = null)
    {
        if (!TryReadDirect(position, destination, disposedTarget))
        {
            return;
        }

        if (position >= window.Start && position + destination.Length <= window.Start + window.Length)
        {
            window.Bytes.AsSpan((int)(position - window.Start), destination.Length).CopyTo(destination);
            return;
        }

        ReadBlocks(position, destination, LookAheadEnd(position, destination.Length), window, disposedTarget);
    }

    /// <summary>
    /// Has <see cref="DefaultWindow"/> cover a range inside the data that is smaller than the window, for the reads that
    /// follow. Does nothing when the whole file is in memory.
    /// </summary>
    public void Prefetch(long position, int length, object? disposedTarget = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this);
        if (length <= 0 || InMemory.Array is not null || position < 0 || position >= Length)
        {
            return;
        }

        if (position < DefaultWindow.Start || position + length > DefaultWindow.Start + DefaultWindow.Length)
        {
            Span<byte> single = stackalloc byte[1];
            ReadBlocks(position, single, LookAheadEnd(position, (int)Math.Min(length, Length - position)), DefaultWindow, disposedTarget);
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> without disturbing a window,
    /// also when nothing after them can be read: for tables that are read in batches.
    /// </summary>
    public void ReadExact(long position, Span<byte> destination, object? disposedTarget = null)
    {
        if (TryReadDirect(position, destination, disposedTarget))
        {
            ReadBlocks(position, destination, position + destination.Length, null, disposedTarget);
        }
    }

    /// <summary>
    /// Returns <paramref name="length"/> bytes at <paramref name="position"/>: a slice of the in-memory file when
    /// possible (no copy), otherwise the bytes read through <paramref name="window"/> into <paramref name="scratch"/>
    /// (grown as needed).
    /// </summary>
    public ReadOnlyMemory<byte> GetBytes(long position, int length, ref byte[]? scratch, Window window, object? disposedTarget = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this);
        if (InMemory.Array is not null)
        {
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

        Read(position, scratch.AsSpan(0, length), window, disposedTarget);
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

    /// <summary>The end of a request that looks ahead for the next ones.</summary>
    private long LookAheadEnd(long position, int length) =>
        position + Math.Max(length, Math.Min(StreamBlocks.BlockSize, Length - position));

    /// <summary>
    /// Reads through the shared blocks, given that the stream can be read up to <paramref name="end"/>, and copies the block
    /// used last to <paramref name="window"/>.
    /// </summary>
    private void ReadBlocks(long position, Span<byte> destination, long end, Window? window, object? disposedTarget)
    {
        using Lock.Scope scope = _streamLock.EnterScope();

        // Also when the bytes are held: that must not decide whether using a closed stream fails.
        EnsureReadableCore(disposedTarget);
        try
        {
            _blocks!.Read(position, destination, end, disposedTarget);
        }
        catch (EndOfStreamException ex)
        {
            throw _profile.CreateUnexpectedEndException(end, ex);
        }

        if (window is not null && destination.Length < StreamBlocks.BlockSize)
        {
            (long start, ReadOnlyMemory<byte> block) = _blocks.LastUsed;
            window.Bytes ??= new byte[StreamBlocks.BlockSize];
            block.Span.CopyTo(window.Bytes);
            window.Start = start;
            window.Length = block.Length;
        }
    }

    /// <summary>Fills <paramref name="destination"/> from the stream; the caller holds <see cref="_streamLock"/>.</summary>
    private void ReadFromStream(long position, Span<byte> destination, object? disposedTarget)
    {
        GetStream(disposedTarget).Position = _origin + position;
        while (!destination.IsEmpty)
        {
            // Not ReadExactly: a stream that returns fewer bytes than asked for, and stopped the reads while it did
            // so, must not be called for the rest.
            int read = GetStream(disposedTarget).Read(destination);
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }

            destination = destination[read..];
        }
    }

    /// <summary>The stream, unless it must not be called any more; the caller holds <see cref="_streamLock"/>.</summary>
    private Stream GetStream(object? disposedTarget)
    {
        Stream? stream = _stream;
        ObjectDisposedException.ThrowIf(_disposed || _stopped || stream is null, disposedTarget ?? this);
        return stream;
    }

    /// <summary>
    /// Makes every further use of the underlying stream fail as if this source were disposed, without releasing
    /// anything: for code that the stream runs itself during a read, which <see cref="Dispose"/> must not overlap.
    /// </summary>
    public void StopReading() => _stopped = true;

    /// <summary>Releases the owned copy (closing and deleting a temporary file) and drops the caller's stream. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DefaultWindow.Clear();
        using (_streamLock.EnterScope())
        {
            _blocks?.Dispose();
        }

        InMemory = default; // drop the in-memory copy and the caller's stream so a disposed document retains neither
        Stream? stream = _stream;
        _stream = null;
        if (OwnsStream)
        {
            stream?.Dispose();
        }
    }

    /// <summary>One reader's copy of the block it used last, and where that starts in the data.</summary>
    internal sealed class Window
    {
        public byte[]? Bytes { get; set; }

        public long Start { get; set; }

        /// <summary>The number of valid bytes: 0 before the first read.</summary>
        public int Length { get; set; }

        public void Clear()
        {
            Bytes = null;
            Length = 0;
        }
    }
}
