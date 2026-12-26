using System.Buffers;
using System.Numerics;

namespace DocuNet.Core.Internal;

/// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/> of the data.</summary>
/// <param name="position">The position of the first byte.</param>
/// <param name="destination">The bytes to fill.</param>
/// <param name="disposedTarget">The object to name when the stream may not be read any more.</param>
/// <exception cref="EndOfStreamException">The stream ended before that.</exception>
internal delegate void StreamBlockReader(long position, Span<byte> destination, object? disposedTarget);

/// <summary>
/// Reads parts of a seekable stream in any order with few reads of the stream itself: it is read in blocks of
/// <see cref="BlockSize"/>, and the most recently used ones are kept, up to <see cref="MaxHeldBytes"/>.
/// </summary>
/// <remarks>
/// <para>
/// A block starts at the first byte that is needed and not held. Where it would run into one that is held, or past the
/// end, it starts that much earlier instead. So bytes that are held are not read again, going backwards takes as few reads
/// as going forwards, and the end of a file, where its structure often is, is read at once.
/// </para>
/// <para>
/// Not thread-safe: the owner serialises all calls, and checks that the reads lie inside the stream. The stream may call
/// back into the owner during a read, on the same thread.
/// </para>
/// </remarks>
/// <param name="readStream">Reads the stream.</param>
/// <param name="length">The number of bytes there are.</param>
/// <param name="pool">Where the memory of the blocks comes from: the shared pool unless given (by tests).</param>
internal sealed class StreamBlocks(StreamBlockReader readStream, long length, ArrayPool<byte>? pool = null) : IDisposable
{
    /// <summary>The size of a block (64 KiB), unless it fills a gap. Requests of this size or more are read directly, and not kept.</summary>
    internal const int BlockSize = 64 * 1024;

    /// <summary>The most memory kept (2 MiB), counting the whole rented arrays rather than the parts of them in use.</summary>
    internal const int MaxHeldBytes = 2 * 1024 * 1024;

    /// <summary>The most blocks kept, however small they are: a request looks through all of them.</summary>
    internal const int MaxBlocks = 64;

    private readonly ArrayPool<byte> _pool = pool ?? ArrayPool<byte>.Shared;

    /// <summary>The blocks held, the most recently used last. Their arrays are rented, and may be longer than the block.</summary>
    private readonly List<(long Start, long End, byte[] Bytes)> _blocks = [];
    private bool _disposed;

    /// <summary>
    /// The part of the stream that the last request which looked ahead, and was served, needed to be readable. It only ever
    /// spares a later request from needing more; it never makes one need more than it asked for.
    /// </summary>
    private long _aheadStart;
    private long _aheadEnd;

    /// <summary>The total length of the rented arrays, including one that is being filled.</summary>
    internal int HeldBytes { get; private set; }

    /// <summary>The number of blocks held.</summary>
    internal int Count => _blocks.Count;

    /// <summary>The block used last, which holds the last byte of the latest request smaller than <see cref="BlockSize"/>, and its position.</summary>
    public (long Start, ReadOnlyMemory<byte> Bytes) LastUsed =>
        _blocks is [.., (long start, long end, byte[] bytes)] ? (start, bytes.AsMemory(0, (int)(end - start))) : default;

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes at <paramref name="position"/>.</summary>
    /// <param name="position">The position of the first byte.</param>
    /// <param name="destination">The bytes to fill.</param>
    /// <param name="end">
    /// The position up to which the stream has to be readable: the end of the request or, to look ahead for the next ones, up
    /// to <see cref="BlockSize"/> from its start.
    /// </param>
    /// <param name="disposedTarget">Passed on to the reader of the stream.</param>
    /// <exception cref="EndOfStreamException">The stream ended before <paramref name="end"/>.</exception>
    public void Read(long position, Span<byte> destination, long end, object? disposedTarget = null)
    {
        if (destination.Length >= BlockSize)
        {
            readStream(position, destination, disposedTarget);
            return;
        }

        long requestEnd = position + destination.Length;
        bool lookedAheadFor = position >= _aheadStart && requestEnd <= _aheadEnd;
        if (lookedAheadFor)
        {
            end = Math.Min(end, _aheadEnd); // an earlier request did that already: whether more can be read does not matter
        }

        int done = 0;
        while (done < destination.Length)
        {
            long next = position + done;
            int index = Find(next);
            if (index < 0)
            {
                (long blockStart, long blockEnd) = BlockAt(next);
                try
                {
                    Hold(blockStart, blockEnd, disposedTarget);
                }
                catch (IOException) when (blockStart < next || blockEnd > end)
                {
                    // The bytes that cannot be read may be ones that nobody asked for: the part the caller named decides.
                    Hold(next, end, disposedTarget);
                }
            }
            else if (index < _blocks.Count - 1)
            {
                (long Start, long End, byte[] Bytes) used = _blocks[index];
                _blocks.RemoveAt(index);
                _blocks.Add(used);
            }

            (long start, long heldEnd, byte[] bytes) = _blocks[^1];
            int count = (int)Math.Min(heldEnd - next, destination.Length - done);
            bytes.AsSpan((int)(next - start), count).CopyTo(destination[done..]);
            done += count;
        }

        if (!lookedAheadFor && end > requestEnd)
        {
            (_aheadStart, _aheadEnd) = (position, end);
        }
    }

    /// <summary>The index of the block that holds <paramref name="position"/>, or -1.</summary>
    private int Find(long position)
    {
        int index = _blocks.Count - 1;
        while (index >= 0 && (position < _blocks[index].Start || position >= _blocks[index].End))
        {
            index--;
        }

        return index;
    }

    /// <summary>The block to read for <paramref name="position"/>, which is not held.</summary>
    private (long Start, long End) BlockAt(long position)
    {
        long before = 0;
        long after = length;
        foreach ((long start, long heldEnd, _) in _blocks)
        {
            if (start > position)
            {
                after = Math.Min(after, start);
            }
            else
            {
                before = Math.Max(before, heldEnd);
            }
        }

        long end = Math.Min(position + BlockSize, after);
        return (Math.Max(end - BlockSize, before), end);
    }

    /// <summary>Reads a block, after making room for it by dropping the least recently used ones.</summary>
    private void Hold(long start, long end, object? disposedTarget)
    {
        int size = (int)(end - start);

        // Before renting, so that the pool can hand out the memory of a dropped block again. The shared pool rounds up to a
        // power of two; one that returns even more has to make room for that too.
        MakeRoom((int)BitOperations.RoundUpToPowerOf2((uint)size));
        byte[] bytes = _pool.Rent(size);
        MakeRoom(bytes.Length);
        HeldBytes += bytes.Length;
        bool held = false;
        try
        {
            readStream(start, bytes.AsSpan(0, size), disposedTarget);
            ObjectDisposedException.ThrowIf(_disposed, disposedTarget ?? this); // by the stream, while it was read
            MakeRoom(0); // for blocks that the stream had read meanwhile
            _blocks.Add((start, end, bytes));
            held = true;
        }
        finally
        {
            if (!held)
            {
                HeldBytes -= bytes.Length;
                _pool.Return(bytes);
            }
        }
    }

    /// <summary>Drops the least recently used blocks until another one of <paramref name="bytes"/> bytes fits.</summary>
    private void MakeRoom(int bytes)
    {
        while (_blocks.Count > 0 && (_blocks.Count >= MaxBlocks || HeldBytes + bytes > MaxHeldBytes))
        {
            byte[] dropped = _blocks[0].Bytes;
            _blocks.RemoveAt(0);
            HeldBytes -= dropped.Length;
            _pool.Return(dropped);
        }
    }

    /// <summary>Gives the memory of the blocks back. Idempotent.</summary>
    public void Dispose()
    {
        _disposed = true;
        foreach ((_, _, byte[] bytes) in _blocks)
        {
            HeldBytes -= bytes.Length;
            _pool.Return(bytes);
        }

        _blocks.Clear();
    }
}
