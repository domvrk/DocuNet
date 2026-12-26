using DocuNet.Core.Documents;

namespace DocuNet.Imaging.Internal;

/// <summary>
/// The first and last bytes of a large seekable stream that may only be read asynchronously. A synchronous parser that
/// needs no others can run on them, instead of on a copy of the whole input: many files describe their pages at the end.
/// </summary>
/// <remarks>
/// <para>
/// There is one attempt. When the parser needs anything else, it either starts over or goes on where it was (when the copy
/// still <see cref="EndsLike">ends like</see> this stream) on a copy of the input, which is to be made by reading this stream asynchronously from its start. That goes on where reading the input stopped, so an
/// attempt in vain costs one read elsewhere (of the end), and never more.
/// </para>
/// <para>
/// The bytes in between are refused with a <see cref="SparseReadMissException"/>, a cancellation, because parsers already let a
/// cancellation through from everywhere: their recovery of damaged files does not take it for damage.
/// </para>
/// </remarks>
internal sealed class SparseReadStream : Stream
{
    /// <summary>
    /// Shorter inputs are copied (128 MiB). The read that may be in vain takes a tenth of the time of a copy at most, also
    /// on storage where it takes as long as reading 10 MB in a row: 100 ms at 100 MB/s, say.
    /// </summary>
    internal const int MinInputBytes = 128 * 1024 * 1024;

    /// <summary>The share of the input that is read of its end, up to <see cref="MaxTailBytes"/>.</summary>
    internal const int TailShare = 64;

    /// <summary>The most that is read of the end (4 MiB).</summary>
    internal const int MaxTailBytes = 4 * 1024 * 1024;

    /// <summary>What is read of the start: two of the 64 KiB windows the parsers read, which may start anywhere in the first.</summary>
    internal const int HeadBytes = 2 * 64 * 1024;

    private readonly Stream _input;
    private readonly byte[] _head;
    private readonly ReadOnlyMemory<byte> _tail;
    private bool _missed;

    private SparseReadStream(Stream input, long length, byte[] head, ReadOnlyMemory<byte> tail)
    {
        _input = input;
        _head = head;
        _tail = tail;
        Length = length;
    }

    /// <summary>The bytes of the input from its position when this stream was opened.</summary>
    public override long Length { get; }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => true;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Position { get; set; }

    /// <summary>
    /// Reads the end and the start of <paramref name="input"/>. Returns null, with the input back where it was, when it is
    /// to be opened as it is: it is not seekable, is a memory or file stream (which is read in place), is short, exceeds
    /// <paramref name="maxBytes"/> (which opening it reports), or does not end where it says.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async ValueTask<SparseReadStream?> OpenAsync(Stream input, long maxBytes, CancellationToken cancellationToken)
    {
        if (!input.CanSeek || input.GetType() == typeof(MemoryStream) || input.GetType() == typeof(FileStream))
        {
            return null;
        }

        long origin = input.Position;
        long length = input.Length - origin;
        if (length < MinInputBytes || length > maxBytes)
        {
            return null;
        }

        int tailLength = (int)Math.Min(length / TailShare, MaxTailBytes);
        byte[] tail = new byte[tailLength + 1]; // one more, to see that nothing follows
        input.Position = origin + length - tailLength;
        bool endsAsStated = await ReadUpToAsync(input, tail, cancellationToken).ConfigureAwait(false) == tailLength;
        input.Position = origin;
        if (!endsAsStated)
        {
            return null;
        }

        byte[] head = new byte[HeadBytes];
        if (await ReadUpToAsync(input, head, cancellationToken).ConfigureAwait(false) == head.Length)
        {
            return new SparseReadStream(input, length, head, tail.AsMemory(0, tailLength));
        }

        input.Position = origin;
        return null;
    }

    /// <summary>
    /// Runs <paramref name="parse"/> on this stream. Returns null when it needed bytes that are not held; this stream is
    /// then at its start, ready to be copied.
    /// </summary>
    public DocumentInfo? TryParse(Func<Stream, DocumentInfo> parse)
    {
        DocumentInfo? result = null;
        try
        {
            result = parse(this);
        }
        catch (Exception) when (_missed)
        {
            // Not the verdict on the input.
        }

        Position = 0;
        return _missed ? null : result;
    }

    /// <summary>
    /// Whether a copy made from this stream has the length and the end the parser saw (its start always is what the parser
    /// saw), so that what was parsed here holds for the copy too. The input may have changed while it was copied.
    /// </summary>
    /// <param name="length">The length of the copy.</param>
    /// <param name="read">Reads a number of bytes at a position of the copy.</param>
    public bool EndsLike(long length, Func<long, int, ReadOnlyMemory<byte>> read) =>
        length == Length && read(length - _tail.Length, _tail.Length).Span.SequenceEqual(_tail.Span);

    /// <inheritdoc />
    /// <exception cref="SparseReadMissException">The bytes are not held.</exception>
    public override int Read(Span<byte> buffer)
    {
        long tailStart = Length - _tail.Length;
        if (Position >= _head.Length && Position < tailStart)
        {
            _missed = true;
            throw new SparseReadMissException();
        }

        ReadOnlySpan<byte> held = Position < tailStart ? _head.AsSpan((int)Position) : _tail.Span[(int)Math.Min(Position - tailStart, _tail.Length)..];
        int count = Math.Min(held.Length, buffer.Length);
        held[..count].CopyTo(buffer);
        Position += count;
        return count;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <summary>
    /// Copies the start, and then goes on in the input itself (without moving <see cref="Position"/>) to its end, whose bytes
    /// are read again: only sequential reading from position 0 is supported.
    /// </summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position >= _head.Length)
        {
            return _input.ReadAsync(buffer, cancellationToken);
        }

        int count = Math.Min(_head.Length - (int)Position, buffer.Length);
        _head.AsMemory((int)Position, count).CopyTo(buffer);
        Position += count;
        return ValueTask.FromResult(count);
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Flush()
    {
        // Nothing to flush: the stream is read-only.
    }

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Reads until <paramref name="buffer"/> is full or the input ends; returns the bytes read.</summary>
    private static async ValueTask<int> ReadUpToAsync(Stream input, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        int read;
        do
        {
            cancellationToken.ThrowIfCancellationRequested(); // also when the input ignores the token
            read = await input.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);
            total += read;
        }
        while (read > 0 && total < buffer.Length);

        return total;
    }
}

/// <summary>A parser needs bytes that a <see cref="SparseReadStream"/> does not hold.</summary>
#pragma warning disable S3871 // Internal control flow: the codecs that read a SparseReadStream never let it out.
internal sealed class SparseReadMissException() : OperationCanceledException("Bytes of the input that were not read are needed.");
#pragma warning restore S3871
