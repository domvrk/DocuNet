using DocuNet.Core.Codecs;

namespace DocuNet.Imaging.Internal;

/// <summary>
/// Forward reader for the headers of an image file, behind the single-image codecs' <see cref="IFormatCodec.Identify"/>:
/// it reads the caller's stream in small pieces and never more than <see cref="BufferSize"/> bytes ahead of what the
/// parser asked for, so pixel data is neither loaded nor waited for (the GIF codec uses it to walk a whole file).
/// </summary>
/// <remarks>
/// One parser serves both the synchronous and the asynchronous API. A reader created by <see cref="ForSync"/> performs
/// only synchronous reads, so every operation on it completes synchronously (see <see cref="Run{T}"/>); one created by
/// <see cref="ForAsync"/> performs only asynchronous reads. Skipped bytes of a seekable stream are seeked over, not read.
/// </remarks>
internal sealed class HeaderReader
{
    /// <summary>The most bytes read past the current position, and the most requested from the stream at a time.</summary>
    internal const int BufferSize = 256;

    /// <summary>The most bytes <see cref="ReadAsync"/> allocates ahead of the data on a stream that cannot tell its length.</summary>
    private const int ChunkSize = 64 * 1024;

    private readonly Stream _input;
    private readonly bool _asynchronous;
    private readonly string _format;
    private readonly long _maxBytes;
    private readonly CancellationToken _cancellationToken;
    private readonly byte[] _buffer = new byte[BufferSize];
    private int _bufferPosition;
    private int _bufferLength;

    /// <summary>The bytes taken from the stream so far, read or seeked over.</summary>
    private long _consumed;

    private HeaderReader(Stream input, ImageDecodeLimits limits, string format, bool asynchronous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        _input = input;
        _asynchronous = asynchronous;
        _format = format;
        _maxBytes = ImageIO.BufferedInputBudget(limits);
        _cancellationToken = cancellationToken;
        ImageIO.CheckSeekableRemaining(input, _maxBytes, format);
    }

    /// <summary>How far the parser has got, in bytes from where the reader started.</summary>
    public long Position => _consumed - (_bufferLength - _bufferPosition);

    /// <summary>Creates a reader that only reads <paramref name="input"/> synchronously.</summary>
    /// <exception cref="ImageCodecException">The rest of a seekable input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    /// <remarks>The token is only observed by <see cref="ThrowIfCancellationRequested"/>.</remarks>
    public static HeaderReader ForSync(Stream input, ImageDecodeLimits limits, string format, CancellationToken cancellationToken = default) =>
        new(input, limits, format, asynchronous: false, cancellationToken);

    /// <summary>Creates a reader that only reads <paramref name="input"/> asynchronously.</summary>
    /// <exception cref="ImageCodecException">The rest of a seekable input exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    public static HeaderReader ForAsync(Stream input, ImageDecodeLimits limits, string format, CancellationToken cancellationToken) =>
        new(input, limits, format, asynchronous: true, cancellationToken);

    /// <summary>Returns the result of a parser that ran on a <see cref="ForSync"/> reader, and so has already completed.</summary>
    public static T Run<T>(ValueTask<T> parser)
    {
        Task<T> task = parser.AsTask();
        return task.IsCompleted
            ? task.GetAwaiter().GetResult()
            : throw new InvalidOperationException("A synchronous header reader must not go asynchronous.");
    }

    /// <summary>Fills <paramref name="destination"/>; returns false when the input has already ended.</summary>
    /// <exception cref="ImageCodecException">The input ends part-way, or exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    public async ValueTask<bool> TryReadAsync(Memory<byte> destination)
    {
        int filled = 0;
        while (filled < destination.Length)
        {
            if (_bufferPosition == _bufferLength && !await FillBufferAsync().ConfigureAwait(false))
            {
                return filled == 0 ? false : throw Truncated();
            }

            int count = Math.Min(destination.Length - filled, _bufferLength - _bufferPosition);
            _buffer.AsSpan(_bufferPosition, count).CopyTo(destination.Span[filled..]);
            _bufferPosition += count;
            filled += count;
        }

        return true;
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes into a new array.</summary>
    /// <exception cref="ImageCodecException">The input ends before that, or exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    /// <remarks>
    /// The count usually comes from the file, so it is checked before anything is allocated: against the input budget,
    /// and on a seekable stream against the bytes left. On a stream that cannot tell its length, a large count is read
    /// into a buffer that grows with the data actually received, so a short input never costs the declared size.
    /// </remarks>
    public async ValueTask<byte[]> ReadAsync(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (Position + count > _maxBytes)
        {
            throw ImageCodecException.LimitExceeded($"{_format}: input exceeds the {_maxBytes} byte limit");
        }

        int buffered = _bufferLength - _bufferPosition;
        if (_input.CanSeek && count - buffered > _input.Length - _input.Position)
        {
            throw Truncated();
        }

        if (count <= ChunkSize || _input.CanSeek)
        {
            byte[] data = new byte[count];
            return await TryReadAsync(data).ConfigureAwait(false) ? data : throw Truncated();
        }

        byte[] grown = new byte[ChunkSize];
        int filled = 0;
        while (filled < count)
        {
            if (filled == grown.Length)
            {
                Array.Resize(ref grown, (int)Math.Min(count, (long)grown.Length * 2));
            }

            if (!await TryReadAsync(grown.AsMemory(filled, grown.Length - filled)).ConfigureAwait(false))
            {
                throw Truncated();
            }

            filled = grown.Length;
        }

        return grown;
    }


    /// <summary>Skips <paramref name="count"/> bytes: seeks over them when the stream allows it, else reads and drops them.</summary>
    /// <exception cref="ImageCodecException">The input ends before that, or exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    public async ValueTask SkipAsync(long count)
    {
        int buffered = (int)Math.Min(count, _bufferLength - _bufferPosition);
        _bufferPosition += buffered;
        count -= buffered;
        if (count > 0 && _input.CanSeek)
        {
            if (count > _input.Length - _input.Position)
            {
                throw Truncated();
            }

            _input.Position += count;
            _consumed += count;
            return;
        }

        while (count > 0)
        {
            if (!await FillBufferAsync().ConfigureAwait(false))
            {
                throw Truncated();
            }

            _bufferPosition = (int)Math.Min(count, _bufferLength);
            count -= _bufferPosition;
        }
    }

    /// <summary>
    /// For parsers that walk a whole file: reading buffered bytes and seeking do not observe cancellation by themselves.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token the reader was created with was cancelled.</exception>
    public void ThrowIfCancellationRequested() => _cancellationToken.ThrowIfCancellationRequested();

    public ImageCodecException Truncated() => new($"{_format}: the file ends inside its header");

    /// <summary>Replaces the (used up) buffer with the next bytes of the input; returns false at its end.</summary>
    private async ValueTask<bool> FillBufferAsync()
    {
        // Ask for at most one byte past the budget, to notice an input that exceeds it.
        int size = (int)Math.Min(BufferSize, _maxBytes - _consumed + 1);
        int read = _asynchronous
            ? await _input.ReadAsync(_buffer.AsMemory(0, size), _cancellationToken).ConfigureAwait(false)
#pragma warning disable CA1849, S6966 // this is the synchronous path of a method shared by both APIs
            : _input.Read(_buffer, 0, size);
#pragma warning restore CA1849, S6966
        _bufferPosition = 0;
        _bufferLength = Math.Max(read, 0);
        _consumed += _bufferLength;
        if (_consumed > _maxBytes)
        {
            throw ImageCodecException.LimitExceeded($"{_format}: input exceeds the {_maxBytes} byte limit");
        }

        return _bufferLength > 0;
    }
}
