namespace DocuNet.Pdf.Tests;

/// <summary>
/// A (by default non-seekable) stream that only allows asynchronous I/O, like an ASP.NET Core request or response body with
/// <c>AllowSynchronousIO = false</c> or a cloud blob stream: every synchronous <c>Read</c>, <c>Write</c> and
/// <c>Flush</c> throws <see cref="NotSupportedException"/>.
/// </summary>
/// <remarks>
/// A readable instance serves <paramref name="data"/>; a writable one collects what is written (see <see cref="ToArray"/>).
/// Reads are served in chunks of at most <see cref="MaxChunk"/> bytes to exercise partial reads. When
/// <see cref="CancelAfterBytes"/> is set, <see cref="CancelSource"/> is cancelled once that many bytes have passed;
/// when <see cref="FailAfterBytes"/> is set, reads throw <see cref="IOException"/> once that many bytes have been read.
/// A <see cref="ForSeekableReading"/> instance supports <see cref="Length"/>, <see cref="Position"/> and
/// <see cref="Seek"/> (like an Azure blob <c>OpenReadAsync</c> stream) but still refuses synchronous reads, counting
/// every attempt in <see cref="SyncReadAttempts"/>.
/// </remarks>
internal sealed class AsyncOnlyStream : Stream
{
    private const int MaxChunk = 7919;

    private readonly MemoryStream _inner;
    private readonly bool _readable;
    private readonly bool _seekable;

    private AsyncOnlyStream(MemoryStream inner, bool readable, CancellationTokenSource? cancelSource, long cancelAfterBytes, bool seekable = false)
    {
        _inner = inner;
        _readable = readable;
        _seekable = seekable;
        CancelSource = cancelSource;
        CancelAfterBytes = cancelAfterBytes;
    }

    /// <summary>A seekable input serving <paramref name="data"/> that still refuses (and counts) synchronous reads.</summary>
    public static AsyncOnlyStream ForSeekableReading(byte[] data) =>
        new(new MemoryStream(data, writable: false), readable: true, cancelSource: null, cancelAfterBytes: 0, seekable: true);

    /// <summary>When positive, reads throw <see cref="IOException"/> once this many bytes have been read.</summary>
    public long FailAfterBytes { get; set; }

    /// <summary>The number of synchronous read calls attempted (each of which threw).</summary>
    public int SyncReadAttempts { get; private set; }

    /// <summary>An async-only, non-seekable input serving <paramref name="data"/>.</summary>
    public static AsyncOnlyStream ForReading(byte[] data, CancellationTokenSource? cancelSource = null, long cancelAfterBytes = 0) =>
        new(new MemoryStream(data, writable: false), readable: true, cancelSource, cancelAfterBytes);

    /// <summary>An async-only, non-seekable output.</summary>
    public static AsyncOnlyStream ForWriting(CancellationTokenSource? cancelSource = null, long cancelAfterBytes = 0) =>
        new(new MemoryStream(), readable: false, cancelSource, cancelAfterBytes);

    /// <summary>When positive, <see cref="CancelSource"/> is cancelled once this many bytes have been read or written.</summary>
    public long CancelAfterBytes { get; }

    /// <summary>The source cancelled after <see cref="CancelAfterBytes"/>.</summary>
    public CancellationTokenSource? CancelSource { get; }

    /// <summary>Bytes read or written so far.</summary>
    public long Transferred { get; private set; }

    /// <summary>The number of asynchronous flushes.</summary>
    public int AsyncFlushes { get; private set; }

    public override bool CanRead => _readable;

    public override bool CanSeek => _seekable;

    public override bool CanWrite => !_readable;

    public override long Length => _seekable ? _inner.Length : throw new NotSupportedException();

    public override long Position
    {
        get => _seekable ? _inner.Position : throw new NotSupportedException();
        set
        {
            if (!_seekable)
            {
                throw new NotSupportedException();
            }

            _inner.Position = value;
        }
    }

    public byte[] ToArray() => _inner.ToArray();

    public override int Read(byte[] buffer, int offset, int count) => throw SyncReadNotAllowed();

    public override int Read(Span<byte> buffer) => throw SyncReadNotAllowed();

    public override int ReadByte() => throw SyncReadNotAllowed();

    public override void Write(byte[] buffer, int offset, int count) => throw SyncNotAllowed();

    public override void Write(ReadOnlySpan<byte> buffer) => throw SyncNotAllowed();

    public override void WriteByte(byte value) => throw SyncNotAllowed();

    public override void Flush() => throw SyncNotAllowed();

    public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) => throw SyncReadNotAllowed();

    public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state) => throw SyncNotAllowed();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_readable)
        {
            throw new NotSupportedException();
        }

        await Task.Yield(); // complete asynchronously, like a real network stream
        cancellationToken.ThrowIfCancellationRequested();
        if (FailAfterBytes > 0 && Transferred >= FailAfterBytes)
        {
            throw new IOException("Simulated connection reset.");
        }

        int read = _inner.Read(buffer.Span[..Math.Min(buffer.Length, MaxChunk)]);
        Advance(read);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_readable)
        {
            throw new NotSupportedException();
        }

        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        _inner.Write(buffer.Span);
        Advance(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        AsyncFlushes++;
    }

    public override long Seek(long offset, SeekOrigin origin) => _seekable ? _inner.Seek(offset, origin) : throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Advance(long count)
    {
        Transferred += count;
        if (CancelAfterBytes > 0 && Transferred >= CancelAfterBytes)
        {
            CancelSource?.Cancel();
        }
    }

    private NotSupportedException SyncReadNotAllowed()
    {
        SyncReadAttempts++;
        return SyncNotAllowed();
    }

    private static NotSupportedException SyncNotAllowed() =>
        new("Synchronous operations are disallowed (AllowSynchronousIO = false); use the asynchronous methods.");
}
