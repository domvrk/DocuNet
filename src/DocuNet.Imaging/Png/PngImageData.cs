using System.Buffers.Binary;

namespace DocuNet.Imaging.Png;

/// <summary>
/// The contents of all <c>IDAT</c> chunks of a file held in memory, read as one stream without joining them first.
/// </summary>
/// <remarks>
/// Only the first chunk's position is kept; the others are found again by walking the chunks while reading. A file of
/// very many tiny chunks therefore needs no more memory than any other.
/// </remarks>
internal sealed class PngImageData : Stream
{
    private byte[] _file = [];

    /// <summary>The offset of the next byte to read.</summary>
    private int _position;

    /// <summary>The bytes left in the current chunk.</summary>
    private int _chunkRemaining;

    /// <summary>The bytes left in all chunks.</summary>
    private int _remaining;

    private int _length;

    /// <summary>The last four bytes of the data, big-endian: the checksum of the zlib stream (when there are four).</summary>
    public uint Trailer { get; private set; }

    public override long Length => _length;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Position
    {
        get => _length - _remaining;
        set => throw new NotSupportedException();
    }

    /// <summary>Appends the contents of a checked <c>IDAT</c> chunk; all of them come before the first read.</summary>
    /// <param name="file">The PNG file, the same for every chunk.</param>
    /// <param name="offset">The offset of the chunk's data.</param>
    /// <param name="length">The length of the chunk's data.</param>
    public void Add(byte[] file, int offset, int length)
    {
        if (_length == 0)
        {
            _file = file;
            _position = offset;
            _chunkRemaining = length;
        }

        _length += length;
        _remaining += length;
        foreach (byte value in file.AsSpan(offset, length)[^Math.Min(4, length)..])
        {
            Trailer = (Trailer << 8) | value;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length && _remaining > 0)
        {
            if (_chunkRemaining == 0)
            {
                NextChunk();
                continue;
            }

            int count = Math.Min(buffer.Length - total, _chunkRemaining);
            _file.AsSpan(_position, count).CopyTo(buffer[total..]);
            total += count;
            _position += count;
            _chunkRemaining -= count;
            _remaining -= count;
        }

        return total;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override void Flush()
    {
        // Read-only: nothing to flush.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>
    /// Moves from the end of a chunk's data to the data of the next chunk, or its end when that is not an <c>IDAT</c>
    /// chunk: a damaged ancillary chunk, which counts as absent, may lie between two of them.
    /// </summary>
    private void NextChunk()
    {
        int chunk = _position + 4; // past the CRC
        int length = BinaryPrimitives.ReadInt32BigEndian(_file.AsSpan(chunk));
        _position = chunk + 8;
        if (_file.AsSpan(chunk + 4, 4).SequenceEqual("IDAT"u8))
        {
            _chunkRemaining = length;
        }
        else
        {
            _position += length;
        }
    }
}
