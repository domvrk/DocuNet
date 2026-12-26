using System.Runtime.InteropServices;
using DocuNet.Imaging;

namespace DocuNet.Pdf.Parsing;

/// <summary>
/// Random access to the bytes of a PDF file: either memory the caller supplied (read in place, zero copy) or a
/// <see cref="PdfStreamBackend"/> that reads a stream on demand. Positions are relative to the start of the view.
/// </summary>
/// <remarks>
/// <para>
/// Parsing works on byte windows: <see cref="Parse{T}"/> hands the parser a lexer over the bytes from an offset. For
/// in-memory data the window is the whole file. For a stream the window is read from the stream, starting small;
/// when the parser needs bytes beyond it, the lexer throws <see cref="PdfWindowExhaustedException"/> and the parse is
/// retried on a larger window, so the result is exactly what parsing the whole file would give. Only the bytes an
/// object actually spans (for a stream object, its data) are ever held in memory.
/// </para>
/// <para>A view never owns its backend; whoever opened the backend disposes it.</para>
/// </remarks>
internal sealed class PdfByteSource
{
    /// <summary>The first window used to parse an object (most objects are a few hundred bytes).</summary>
    internal const int DefaultWindowSize = 16 * 1024;

    /// <summary>
    /// How far past the start of a stream's data the <c>endstream</c> keyword is looked for when the stream's
    /// <c>/Length</c> is missing or wrong (64 MiB). Such a stream must be held in a parse window whole, so this also
    /// bounds the memory one damaged stream can take; a longer one fails to parse (and resolves to null).
    /// </summary>
    internal const int MaxEndStreamScanBytes = 64 * 1024 * 1024;

    /// <summary>The chunk read at a time by the <c>endstream</c> scan and the xref rebuild scan.</summary>
    internal const int EndStreamScanChunk = 64 * 1024;

    /// <summary>Room left after a found <c>endstream</c> for the parser to read <c>endobj</c>.</summary>
    private const int EndStreamSlack = 256;

    /// <summary>
    /// When positive, replaces every initial window size on this thread (tests use tiny windows to force the
    /// grow-and-retry path on small files).
    /// </summary>
    [ThreadStatic]
    internal static int TestInitialWindowOverride;

    private readonly ReadOnlyMemory<byte> _memory;
    private readonly PdfStreamBackend? _backend;
    private readonly long _start;

    private PdfByteSource(ReadOnlyMemory<byte> memory)
    {
        _memory = memory;
        Length = memory.Length;
    }

    private PdfByteSource(PdfStreamBackend backend, long start, long length)
    {
        _backend = backend;
        _start = start;
        Length = length;
    }

    /// <summary>The number of bytes in this view.</summary>
    public long Length { get; }

    /// <summary>True when the bytes are in memory (<see cref="Memory"/> is valid) rather than read from a stream.</summary>
    public bool IsInMemory => _backend is null;

    /// <summary>The bytes, when <see cref="IsInMemory"/>.</summary>
    public ReadOnlyMemory<byte> Memory => _backend is null ? _memory : throw new InvalidOperationException("The PDF bytes are not in memory.");

    /// <summary>A view of <paramref name="data"/> (not copied).</summary>
    public static PdfByteSource FromMemory(ReadOnlyMemory<byte> data) => new(data);

    /// <summary>A view of a backend: its memory when the backend holds the file in memory, otherwise the stream.</summary>
    public static PdfByteSource FromBackend(PdfStreamBackend backend) =>
        backend.InMemory is { Array: not null } memory ? new PdfByteSource(memory) : new PdfByteSource(backend, 0, backend.Length);

    /// <summary>The view from <paramref name="start"/> to the end (offsets in the new view are relative to it).</summary>
    public PdfByteSource Slice(long start)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, Length);
        return _backend is null ? new PdfByteSource(_memory[(int)start..]) : new PdfByteSource(_backend, _start + start, Length - start);
    }

    /// <summary>
    /// Returns up to <paramref name="length"/> bytes at <paramref name="position"/> (fewer at the end of the file):
    /// a slice of the memory, or a copy read from the stream.
    /// </summary>
    public ReadOnlyMemory<byte> GetBytes(long position, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        int count = (int)Math.Clamp(Length - position, 0, length);
        if (_backend is null)
        {
            return _memory.Slice((int)Math.Min(position, Length), count);
        }

        byte[] bytes = new byte[count];
        _backend.Read(_start + position, bytes);
        return bytes;
    }

    /// <summary>The byte at <paramref name="position"/>, which must lie inside the view.</summary>
    public byte ReadByte(long position)
    {
        if (_backend is null)
        {
            return _memory.Span[(int)position];
        }

        Span<byte> one = stackalloc byte[1];
        _backend.Read(_start + position, one);
        return one[0];
    }


    /// <summary>
    /// Runs <paramref name="parse"/> on a lexer positioned at <paramref name="offset"/>, growing the window and
    /// retrying while the parser needs bytes beyond it.
    /// </summary>
    /// <remarks>
    /// For in-memory data the lexer spans the whole file and is positioned at <paramref name="offset"/> (positions are
    /// file offsets). For a stream the lexer spans a window starting at <paramref name="offset"/> and is positioned at
    /// 0 (positions are relative to the window). <paramref name="parse"/> may run more than once, so it must not have
    /// side effects that a retry would repeat. The bytes examined, and those read again into a larger window, are
    /// counted against <paramref name="budget"/> when it is given.
    /// </remarks>
    public T Parse<T>(long offset, Func<PdfLexer, T> parse, int initialWindow = DefaultWindowSize, PdfScanBudget? budget = null)
    {
        if (_backend is null)
        {
            return parse(new PdfLexer(_memory, (int)Math.Min(offset, Length)) { ScanBudget = budget });
        }

        if (TestInitialWindowOverride > 0)
        {
            initialWindow = TestInitialWindowOverride;
        }

        long remaining = Math.Max(0, Length - offset);
        int size = (int)Math.Min(initialWindow, remaining);
        long rejectedDeclaredStreamEnd = -1;
        while (true)
        {
            byte[] window = new byte[size];
            _backend.Read(_start + offset, window);
            bool truncated = size < remaining;
            try
            {
                return parse(new PdfLexer(window, 0, truncated)
                {
                    ScanBudget = budget,
                    RejectedDeclaredStreamEnd = rejectedDeclaredStreamEnd,
                });
            }
            catch (PdfWindowExhaustedException ex) when (truncated)
            {
                long next;
                if (ex.DeclaredStreamEnd >= 0)
                {
                    // Probe the declared endpoint with a small read before growing the window, so an oversized wrong
                    // /Length falls back to chunked endstream scanning instead of reading the rest of the file.
                    long declaredPos = offset + ex.DeclaredStreamEnd;
                    if (declaredPos <= Length && PdfObjectParser.IsEndStreamAt(GetBytes(declaredPos, 256).Span, 0, out _))
                    {
                        next = Math.Max((long)size * 4, ex.RequiredLength);
                    }
                    else
                    {
                        long needed = ScanForEndStream(offset + ex.EndStreamSearchFrom, MaxEndStreamScanBytes, budget);
                        if (needed < 0)
                        {
                            throw new PdfParseException("Stream is missing its 'endstream' keyword", offset + ex.EndStreamSearchFrom);
                        }

                        rejectedDeclaredStreamEnd = ex.DeclaredStreamEnd;
                        next = Math.Max(size, needed - offset + EndStreamSlack);
                    }
                }
                else if (ex.EndStreamSearchFrom >= 0)
                {
                    // A stream without a usable /Length: rather than growing the window towards the end of the file,
                    // scan ahead in small chunks for the bytes the endstream search needs, and read just those.
                    long needed = ScanForEndStream(offset + ex.EndStreamSearchFrom, MaxEndStreamScanBytes, budget);
                    if (needed < 0)
                    {
                        throw new PdfParseException("Stream is missing its 'endstream' keyword", offset + ex.EndStreamSearchFrom);
                    }

                    next = Math.Max((long)size * 2, needed - offset + EndStreamSlack);
                }
                else
                {
                    // Grow geometrically (so a long object costs a few retries, not one per window), or straight to the
                    // size the parser asked for (a stream's declared length).
                    next = Math.Max((long)size * 4, ex.RequiredLength);
                }

                size = (int)Math.Min(next, remaining);
                budget?.Charge(size);
            }
        }
    }

    /// <summary>
    /// Scans forward from <paramref name="dataStart"/> (the first byte of a stream's data) in overlapping chunks for the
    /// <c>endstream</c> keyword, applying exactly the candidate ranking of the parser's in-window search, and returns
    /// the file position up to which that search must see bytes to reach the same answer it would on the whole file
    /// (the end of the file when the search runs out of candidates without settling). Returns -1 when the rest of the
    /// file contains no <c>endstream</c> at all.
    /// </summary>
    /// <exception cref="PdfParseException">The search does not settle within <paramref name="budget"/> bytes.</exception>
    internal long ScanForEndStream(long dataStart, long budget, PdfScanBudget? work = null)
    {
        const int Overlap = 8; // "endstream".Length - 1: a keyword split across two chunks is found in the second
        long maxEnd = budget >= Length - dataStart ? Length : dataStart + budget;
        var search = new PdfEndStreamSearch();
        long needed = 0;
        long chunkStart = dataStart;
        long searchFrom = dataStart;
        while (chunkStart < maxEnd)
        {
            int length = (int)Math.Min(EndStreamScanChunk, maxEnd - chunkStart);
            work?.Charge(length);
            ReadOnlySpan<byte> chunk = GetBytes(chunkStart, length).Span;
            int pos = (int)Math.Max(0, searchFrom - chunkStart);
            while (pos < chunk.Length)
            {
                int relative = chunk[pos..].IndexOf("endstream"u8);
                if (relative < 0)
                {
                    break;
                }

                long candidate = chunkStart + pos + relative;
                pos += relative + 1;
                searchFrom = candidate + 1;
                int score = RankEndStreamCandidate(candidate, dataStart, maxEnd, out long candidateNeeds);
                work?.Charge(candidateNeeds - candidate);
                needed = Math.Max(needed, candidateNeeds);
                if (search.Offer(candidate, score))
                {
                    return needed;
                }
            }

            if (chunkStart + length >= maxEnd)
            {
                break;
            }

            chunkStart += length - Overlap;
        }

        if (maxEnd < Length)
        {
            throw new PdfParseException($"Stream data without a usable /Length runs past the {budget} byte scan limit", dataStart);
        }

        // Out of candidates without settling: the whole-file search sees every remaining byte.
        return search.Best < 0 ? -1 : Length;
    }

    /// <summary>Ranks the <c>endstream</c> at <paramref name="candidate"/> by reading a small probe around it.</summary>
    private int RankEndStreamCandidate(long candidate, long dataStart, long maxEnd, out long needed)
    {
        long probeStart = candidate > 0 ? candidate - 1 : 0;
        int index = (int)(candidate - probeStart);
        int probeLength = 256;
        while (true)
        {
            int capped = (int)Math.Min(probeLength, maxEnd - probeStart);
            ReadOnlySpan<byte> probe = GetBytes(probeStart, capped).Span;
            int score = PdfObjectParser.RankEndStreamCandidate(probe, index, candidate == dataStart, out int probeNeeds);

            // A long run of whitespace or comments after the keyword: look further (within the scan budget).
            if (probeNeeds > probe.Length && probeStart + probe.Length < maxEnd)
            {
                probeLength = (int)Math.Min((long)probeLength * 4, maxEnd - probeStart);
                continue;
            }

            needed = Math.Min(probeStart + probeNeeds, maxEnd);
            return score;
        }
    }

    /// <summary>
    /// True when <paramref name="data"/> is a slice of a much larger array (a parse window), so that keeping it would
    /// retain bytes nobody uses.
    /// </summary>
    internal static bool IsSmallSliceOfLargerArray(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array!.Length > 2L * Math.Max(data.Length, 1024);
}

/// <summary>
/// Thrown by a <see cref="PdfLexer"/> over a truncated window (see <see cref="PdfByteSource.Parse{T}"/>) when it needs
/// bytes beyond the window. It never escapes <see cref="PdfByteSource.Parse{T}"/>.
/// </summary>
#pragma warning disable S3871 // Internal control flow between the lexer and PdfByteSource.Parse: callers never see it.
internal sealed class PdfWindowExhaustedException(long requiredLength = 0, int endStreamSearchFrom = -1, long declaredStreamEnd = -1) : Exception("The PDF parse window is too small.")
#pragma warning restore S3871
{
    /// <summary>The window size (from the window start) known to be needed, or 0 when unknown.</summary>
    public long RequiredLength { get; } = requiredLength;

    /// <summary>
    /// When non-negative, the window position where the data of a stream without a usable <c>/Length</c> starts: the
    /// window must reach as far as the <c>endstream</c> search from there needs (see <see cref="PdfByteSource.ScanForEndStream"/>).
    /// </summary>
    public int EndStreamSearchFrom { get; } = endStreamSearchFrom;

    /// <summary>Window-relative offset of a stream's declared <c>/Length</c> endpoint to probe before growing, or -1.</summary>
    public long DeclaredStreamEnd { get; } = declaredStreamEnd;
}

/// <summary>
/// The candidate selection of the <c>endstream</c> search, shared by the parser's in-window search and the chunked
/// scan of <see cref="PdfByteSource.ScanForEndStream"/> so both pick the same keyword. Candidates are offered in file
/// order with their score (-1 when not at a token boundary); see <c>PdfObjectParser.FindEndStream</c>.
/// </summary>
internal struct PdfEndStreamSearch
{
    /// <summary>How many candidates past the first acceptable one are examined before giving up on a better one.</summary>
    private const int MaxExtraCandidates = 8;

    private int _bestScore;
    private int _extraCandidates;

    public PdfEndStreamSearch()
    {
        Best = -1;
        _bestScore = -1;
    }

    /// <summary>The position of the best candidate so far, or -1.</summary>
    public long Best { get; private set; }

    /// <summary>Considers a candidate; returns true when the search has settled and needs no further candidates.</summary>
    public bool Offer(long candidate, int score)
    {
        if (score < 0)
        {
            return false;
        }

        if (score > _bestScore)
        {
            Best = candidate;
            _bestScore = score;
        }

        return _bestScore == 3 || (Best >= 0 && ++_extraCandidates > MaxExtraCandidates);
    }
}

/// <summary>
/// The bytes of a PDF read from a stream without loading it whole (the stream counterpart of <c>TiffByteSource</c>).
/// </summary>
/// <remarks>
/// <para>
/// A seekable input is read in place, from its position when opening started, and is never disposed here: the caller
/// keeps owning it and must keep it open while the document is used. A non-seekable input is copied first: into
/// memory up to <see cref="SpillThresholdBytes"/>, beyond that into a temporary file opened with
/// <see cref="FileOptions.DeleteOnClose"/> (owner-only on Unix); that copy is owned and released by <see cref="Dispose"/>.
/// </para>
/// <para>Small reads go through a 64 KiB window. Reads are serialised with a lock.</para>
/// </remarks>
internal sealed class PdfStreamBackend : IDisposable
{
    /// <summary>The largest non-seekable input kept in memory before spilling to a temporary file (4 MiB).</summary>
    internal const int SpillThresholdBytes = 4 * 1024 * 1024;

    private const int WindowSize = 64 * 1024;
    private const int CopyChunkSize = 81920;

    private readonly Lock _sync = new();
    private readonly long _origin;
    private Stream? _stream;
    private byte[]? _window;
    private long _windowStart;
    private int _windowLength;
    private bool _disposed;

    private PdfStreamBackend(Stream stream, long origin, long length, bool ownsStream)
    {
        _stream = stream;
        _origin = origin;
        Length = length;
        OwnsStream = ownsStream;
        if (ownsStream && stream is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> buffer))
        {
            InMemory = buffer.Slice(0, (int)length);
        }
    }

    /// <summary>The length of the PDF in bytes.</summary>
    public long Length { get; }

    /// <summary>True when the bytes are a copy held by this backend (the input was not seekable).</summary>
    public bool OwnsStream { get; }

    /// <summary>The whole file, when the copy is held in memory.</summary>
    public ArraySegment<byte> InMemory { get; private set; }

    /// <summary>True when the copy was spilled to a temporary file.</summary>
    internal bool IsFileBacked => OwnsStream && _stream is FileStream;

    /// <summary>The temporary file's path, when <see cref="IsFileBacked"/> (for tests).</summary>
    internal string? TempFilePath => IsFileBacked ? ((FileStream)_stream!).Name : null;

    /// <summary>True once disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>Opens a seekable stream without the <see cref="Array.MaxLength"/> cap (for testing 64-bit offsets).</summary>
    internal static PdfStreamBackend OpenUnboundedForTest(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        long origin = input.Position;
        return new PdfStreamBackend(input, origin, Math.Max(0, input.Length - origin), ownsStream: false);
    }

    /// <summary>
    /// Opens <paramref name="input"/>: in place when seekable, otherwise by copying it (memory, then a temporary file).
    /// Either way at most <paramref name="maxBytes"/> are accepted (and at most <see cref="Array.MaxLength"/>, since PDF
    /// offsets are parsed as 32-bit integers).
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the limit.</exception>
    public static PdfStreamBackend Open(Stream input, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        maxBytes = Math.Min(maxBytes, Array.MaxLength);
        if (input.CanSeek)
        {
            long origin = input.Position;
            long remaining = CheckSeekableRemaining(input, maxBytes);
            return new PdfStreamBackend(input, origin, remaining, ownsStream: false);
        }

        return Spill(input, maxBytes);
    }

    /// <summary>
    /// Asynchronously opens <paramref name="input"/>. Only an exact <see cref="MemoryStream"/> or <see cref="FileStream"/> (not a subclass, which may forbid synchronous reads; local
    /// streams whose synchronous reads are cheap and always allowed) is read in place, as by <see cref="Open"/>. Any
    /// other input, seekable or not (a network or cloud blob stream, an ASP.NET Core body), is copied with asynchronous
    /// I/O only (<see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> from the input, into memory and then an
    /// asynchronous temporary file), so later object loading never reads the caller's stream synchronously. A seekable
    /// input's remaining length is checked against the limit before anything is copied. If the copy fails or is
    /// cancelled, the partial copy (and its temporary file) is released.
    /// </summary>
    /// <exception cref="ImageCodecException">The input exceeds the limit.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask<PdfStreamBackend> OpenAsync(Stream input, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if ((input.GetType() == typeof(MemoryStream) || input.GetType() == typeof(FileStream)) && input.CanSeek)
        {
            return Open(input, maxBytes);
        }

        maxBytes = Math.Min(maxBytes, Array.MaxLength);
        if (input.CanSeek)
        {
            CheckSeekableRemaining(input, maxBytes);
        }

        Stream copy = new MemoryStream();
        try
        {
            byte[] chunk = new byte[CopyChunkSize];
            long total = 0;
            while (true)
            {
                // At most one byte past the remaining budget; compared before adding, so the total cannot overflow.
                long budget = maxBytes - total;
                int toRead = budget >= chunk.Length ? chunk.Length : (int)(budget + 1);
                int read = await input.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (read > budget)
                {
                    throw ImageCodecException.LimitExceeded($"PDF: input exceeds the {maxBytes} byte limit");
                }

                total += read;
                if (copy is MemoryStream memory && total > SpillThresholdBytes)
                {
                    copy = CreateTempFile(asynchronous: true);
                    await copy.WriteAsync(memory.GetBuffer().AsMemory(0, (int)memory.Length), cancellationToken).ConfigureAwait(false);
                    await memory.DisposeAsync().ConfigureAwait(false);
                }

                await copy.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
            return new PdfStreamBackend(copy, origin: 0, total, ownsStream: true);
        }
        catch
        {
            await copy.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The bytes left in a seekable <paramref name="input"/>, rejected when over <paramref name="maxBytes"/>.</summary>
    private static long CheckSeekableRemaining(Stream input, long maxBytes)
    {
        long remaining = Math.Max(0, input.Length - input.Position);
        if (remaining > maxBytes)
        {
            throw ImageCodecException.LimitExceeded($"PDF: input of {remaining} bytes exceeds the {maxBytes} byte limit");
        }

        return remaining;
    }

    private static PdfStreamBackend Spill(Stream input, long maxBytes)
    {
        Stream copy = new MemoryStream();
        try
        {
            byte[] chunk = new byte[CopyChunkSize];
            long total = 0;
            while (true)
            {
                // Ask for at most one byte past the remaining budget, to detect a longer input without reading much of
                // it; compared before adding, so the total cannot overflow.
                long budget = maxBytes - total;
                int toRead = budget >= chunk.Length ? chunk.Length : (int)(budget + 1);
                int read = input.Read(chunk, 0, toRead);
                if (read <= 0)
                {
                    break;
                }

                if (read > budget)
                {
                    throw ImageCodecException.LimitExceeded($"PDF: input exceeds the {maxBytes} byte limit");
                }

                total += read;

                // Checked before writing, so the in-memory copy never grows past the threshold.
                if (copy is MemoryStream memory && total > SpillThresholdBytes)
                {
                    copy = CreateTempFile(asynchronous: false);
                    memory.Position = 0;
                    memory.CopyTo(copy);
                    memory.Dispose();
                }

                copy.Write(chunk, 0, read);
            }

            copy.Flush();
            return new PdfStreamBackend(copy, origin: 0, total, ownsStream: true);
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    /// <summary>
    /// An exclusive, randomly named temporary file deleted by the OS when closed; on Unix readable and writable by the
    /// current user only (0600), since the shared temporary directory is visible to other users.
    /// </summary>
    /// <param name="asynchronous">
    /// True to open it with <see cref="FileOptions.Asynchronous"/> (overlapped I/O on Windows), for copies written with
    /// asynchronous writes so they do not block thread-pool threads.
    /// </param>
    internal static FileStream CreateTempFile(bool asynchronous)
    {
        string path = Path.Combine(Path.GetTempPath(), "docunet-pdf-" + Path.GetRandomFileName() + ".tmp");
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
        TestTempFileCreated.Value?.Invoke(path);
        return stream;
    }

    /// <summary>Test hook: when set (for the current async flow), told the path of every temporary file created.</summary>
    internal static readonly AsyncLocal<Action<string>?> TestTempFileCreated = new();

    /// <summary>
    /// Fails once disposed, or when the caller's (not owned) seekable input has been closed, so that using the
    /// document after closing its input fails consistently rather than only when a read misses a cache.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The backend or the caller's stream is closed.</exception>
    public void EnsureReadable()
    {
        Stream? stream = _stream;
        ObjectDisposedException.ThrowIf(_disposed || stream is null, this);
        if (!stream.CanRead)
        {
            throw new ObjectDisposedException(
                stream.GetType().FullName,
                "The PDF input stream was closed; a seekable input is read in place and must stay open until the document is disposed.");
        }
    }

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>.</summary>
    /// <exception cref="PdfParseException">The range lies outside the file, or the stream ended early.</exception>
    /// <exception cref="ObjectDisposedException">The backend or the caller's stream is closed.</exception>
    public void Read(long position, Span<byte> destination)
    {
        lock (_sync)
        {
            EnsureReadable();
            if (position < 0 || position > Length || destination.Length > Length - position)
            {
                throw new PdfParseException($"PDF: read of {destination.Length} bytes at offset {position} lies outside the file");
            }

            if (destination.IsEmpty)
            {
                return;
            }

            if (InMemory.Array is not null)
            {
                InMemory.AsSpan((int)position, destination.Length).CopyTo(destination);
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

                // Invalidate first: a refill that fails part-way must not be served again.
                _windowLength = 0;
                ReadFromStream(position, _window.AsSpan(0, length));
                _windowStart = position;
                _windowLength = length;
            }

            _window.AsSpan((int)(position - _windowStart), destination.Length).CopyTo(destination);
        }
    }

    private void ReadFromStream(long position, Span<byte> destination)
    {
        try
        {
            Stream stream = _stream!;
            stream.Position = _origin + position;
            stream.ReadExactly(destination);
        }
        catch (EndOfStreamException ex)
        {
            throw new PdfParseException($"PDF: the input ended before offset {position + destination.Length}", ex);
        }
    }

    /// <summary>Releases the owned copy (closing and deleting a temporary file) and drops the caller's stream. Idempotent.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _window = null;
            _windowLength = 0;
            InMemory = default;
            Stream? stream = _stream;
            _stream = null;
            if (OwnsStream)
            {
                stream?.Dispose();
            }
        }
    }
}
