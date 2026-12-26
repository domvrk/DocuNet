using System.Buffers;
using DocuNet.Core.Codecs;

namespace DocuNet.Imaging.Internal;

/// <summary>
/// Forward reader for the headers of an image file, behind the single-image codecs' <see cref="IFormatCodec.Identify"/>:
/// it reads the caller's stream in small pieces and never more than <see cref="BufferSize"/> bytes ahead of what the
/// parser asked for, so pixel data is neither loaded nor waited for. Only a parser that has to walk a whole file reads
/// further ahead (see <see cref="ReadAheadWhenSeekable"/>).
/// </summary>
/// <remarks>
/// <para>
/// One parser serves both the synchronous and the asynchronous API. A reader created by <see cref="ForSync"/> performs
/// only synchronous reads, so every operation on it completes synchronously (see <see cref="Run{T}"/>); one created by
/// <see cref="ForAsync"/> performs only asynchronous reads. Skipped bytes of a seekable stream are seeked over, not read.
/// </para>
/// <para>
/// The stream is only read when the parser needs at least one more byte, and whatever a read returns is used before the
/// next one, so an open connection is never waited on for bytes that nobody asked for.
/// </para>
/// </remarks>
internal sealed class HeaderReader : IDisposable
{
    /// <summary>The bytes requested from the stream when the parser needs fewer.</summary>
    internal const int BufferSize = 256;

    /// <summary>
    /// The most bytes requested from the stream at a time, and the most <see cref="ReadAsync"/> allocates ahead of the
    /// data on a stream that cannot tell its length.
    /// </summary>
    internal const int ChunkSize = 64 * 1024;

    private readonly Stream _input;
    private readonly bool _asynchronous;
    private readonly string _format;
    private readonly long _maxBytes;
    private readonly CancellationToken _cancellationToken;

    /// <summary>Rented from the shared pool once it is longer than <see cref="BufferSize"/>.</summary>
    private byte[] _buffer = new byte[BufferSize];
    private int _bufferPosition;
    private int _bufferLength;

    /// <summary>Where the bytes read from the stream end in the buffer; those after the buffer length were read ahead.</summary>
    private int _readLength;

    /// <summary>What is missing from the last portion because the bytes read ahead ended inside it (see <see cref="FillBufferAsync"/>).</summary>
    private int _portionRest;
    private bool _readAhead;

    /// <summary>True when the last read returned all that was asked for, so that the input goes on after it.</summary>
    private bool _readFully;

    /// <summary>The bytes taken from the stream so far, read or seeked over, without those read ahead.</summary>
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

    /// <summary>The bytes of a seekable input after the buffered ones.</summary>
    private long Remaining => _input.Length - _input.Position + (_readLength - _bufferLength);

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

    /// <summary>Returns the result of a parser that runs on <paramref name="reader"/>, and disposes the reader when it is done.</summary>
    /// <remarks>Lets the codecs check their arguments when they are called rather than when their result is awaited.</remarks>
    public static async ValueTask<T> RunAsync<T>(HeaderReader reader, ValueTask<T> parser)
    {
        using (reader)
        {
            return await parser.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// For parsers that walk a whole file in small steps: from now on, reads a seekable input ahead, by at most as many
    /// bytes as were walked already and never more than <see cref="ChunkSize"/> at a time.
    /// </summary>
    /// <remarks>
    /// Has no effect on a stream that cannot seek: what is read past the end of the file there is lost to the caller, who
    /// may have more data in the stream.
    /// </remarks>
    public void ReadAheadWhenSeekable() => _readAhead = _input.CanSeek;

    /// <summary>Returns the buffer to the pool. The input stays open.</summary>
    public void Dispose()
    {
        ReturnBuffer();
        _buffer = [];
        _bufferPosition = _bufferLength = _readLength = 0;
    }

    /// <summary>Fills <paramref name="destination"/>; returns false when the input has already ended.</summary>
    /// <exception cref="ImageCodecException">The input ends part-way, or exceeds <see cref="ImageDecodeLimits.MaxInputBytes"/>.</exception>
    public async ValueTask<bool> TryReadAsync(Memory<byte> destination)
    {
        int filled = 0;
        while (filled < destination.Length)
        {
            if (_bufferPosition == _bufferLength && !await FillBufferAsync(destination.Length - filled).ConfigureAwait(false))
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
        if (_input.CanSeek && count - buffered > Remaining)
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
        while (count > 0 && (_portionRest > 0 || !_input.CanSeek))
        {
            if (!await FillBufferAsync(count).ConfigureAwait(false))
            {
                throw Truncated();
            }

            int skipped = (int)Math.Min(count, _bufferLength - _bufferPosition);
            _bufferPosition += skipped;
            count -= skipped;
        }

        if (count == 0)
        {
            return;
        }

        if (count > Remaining)
        {
            throw Truncated();
        }

        _consumed += count;
        int ahead = (int)Math.Min(count, _readLength - _bufferLength);
        _bufferLength += ahead;
        _bufferPosition = _bufferLength;
        if (count > ahead)
        {
            _input.Position += count - ahead;
        }
    }

    /// <summary>
    /// For parsers that walk a whole file: reading buffered bytes and seeking do not observe cancellation by themselves.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token the reader was created with was cancelled.</exception>
    public void ThrowIfCancellationRequested() => _cancellationToken.ThrowIfCancellationRequested();

    public ImageCodecException Truncated() => new($"{_format}: the file ends inside its header");

    /// <summary>Replaces the (used up) buffer with the next bytes of the input; returns false at its end.</summary>
    /// <param name="wanted">How many more bytes the parser is certain to need, at least 1.</param>
    /// <remarks>
    /// Bytes read ahead are handed out in the same portions in which they would have been read without reading ahead. The
    /// input budget therefore only counts what the parser got to, not data that follows the image, and a skip checks the
    /// length of the input at the same places. A portion cut off by the end of the bytes read ahead is completed next.
    /// </remarks>
    private ValueTask<bool> FillBufferAsync(long wanted)
    {
        // Whole multiples of the small size, so that no more is read past the wanted bytes than in small pieces.
        long portion = Math.Clamp(wanted - (wanted % BufferSize), BufferSize, ChunkSize);

        // Never cross the budget unless the parser actually needs a byte past it (at most one byte past to detect overflow).
        long remaining = _maxBytes - _consumed;
        long cap = wanted > remaining ? remaining + 1 : remaining;
        portion = _portionRest > 0 ? Math.Min(_portionRest, cap) : Math.Min(portion, cap);
        if (_bufferLength < _readLength)
        {
            return new ValueTask<bool>(TakePortion((int)portion));
        }

        int size = PrepareRead((int)portion);
        if (_asynchronous)
        {
            return ReadPortionAsync(size, (int)portion);
        }

        SetRead(_input.Read(_buffer, 0, size), size);
        return new ValueTask<bool>(TakePortion((int)portion));
    }

    private async ValueTask<bool> ReadPortionAsync(int size, int portion)
    {
        SetRead(await _input.ReadAsync(_buffer.AsMemory(0, size), _cancellationToken).ConfigureAwait(false), size);
        return TakePortion(portion);
    }

    /// <summary>Makes room in the (used up) buffer; returns how much to read: the portion, or more when reading ahead.</summary>
    private int PrepareRead(int portion)
    {
        int size = _readAhead
            ? (int)Math.Max(portion, Math.Min(Math.Min(_consumed, ChunkSize), _maxBytes - _consumed + 1))
            : portion;
        _bufferPosition = _bufferLength = _readLength = 0;
        if (size > _buffer.Length)
        {
            ReturnBuffer();
            _buffer = ArrayPool<byte>.Shared.Rent(size);
        }

        return size;
    }

    private void SetRead(int read, int size)
    {
        _readLength = Math.Max(read, 0);
        _readFully = read == size;
    }

    /// <summary>Hands out the next <paramref name="portion"/> of the bytes read, or what there is; returns false when there are none.</summary>
    private bool TakePortion(int portion)
    {
        _bufferPosition = _bufferLength;
        int length = Math.Min(portion, _readLength - _bufferLength);
        _portionRest = _readFully ? portion - length : 0;
        _bufferLength += length;
        _consumed += length;
        if (_consumed > _maxBytes)
        {
            throw ImageCodecException.LimitExceeded($"{_format}: input exceeds the {_maxBytes} byte limit");
        }

        return length > 0;
    }

    private void ReturnBuffer()
    {
        if (_buffer.Length > BufferSize)
        {
            byte[] rented = _buffer;
            _buffer = [];
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
