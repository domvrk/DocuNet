namespace DocuNet.Imaging.Tests;

/// <summary>
/// A large seekable input that takes little memory: zeros, but for some <c>parts</c>. It refuses synchronous reads unless
/// told otherwise, and counts what is read.
/// </summary>
internal sealed class LargeInputStream(long length, params (long Start, byte[] Bytes)[] parts) : Stream
{
    private long _end = -1;

    /// <summary>What the stream holds; may be changed while it is read.</summary>
    public (long Start, byte[] Bytes)[] Parts { get; set; } = parts;

    /// <summary>The bytes the stream really holds.</summary>
    public long ActualLength { get; } = length;

    /// <summary>What is added to <see cref="ActualLength"/> in <see cref="Length"/>.</summary>
    public long LengthError { get; init; }

    /// <summary>The most a read returns.</summary>
    public int MaxRead { get; init; } = int.MaxValue;

    public bool AllowsSynchronousReads { get; init; }

    /// <summary>Called with the number of each read before it is answered.</summary>
    public Action<int>? OnRead { get; init; }

    public int Reads { get; private set; }

    /// <summary>The reads that did not go on where the previous one ended, the first one included.</summary>
    public int Seeks { get; private set; }

    public long BytesRead { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => ActualLength + LengthError;

    public override long Position { get; set; }

    public override int Read(Span<byte> buffer) =>
        AllowsSynchronousReads ? ReadCore(buffer) : throw new NotSupportedException("synchronous read");

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(ReadCore(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void Flush() => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int ReadCore(Span<byte> buffer)
    {
        OnRead?.Invoke(++Reads);
        int count = (int)Math.Clamp(ActualLength - Position, 0, Math.Min(buffer.Length, MaxRead));
        buffer = buffer[..count];
        buffer.Clear();
        foreach ((long start, byte[] bytes) in Parts)
        {
            long from = Math.Max(start, Position);
            long to = Math.Min(start + bytes.Length, Position + count);
            if (from < to)
            {
                bytes.AsSpan((int)(from - start), (int)(to - from)).CopyTo(buffer[(int)(from - Position)..]);
            }
        }

        Seeks += Position == _end ? 0 : 1;
        Position += count;
        _end = Position;
        BytesRead += count;
        return count;
    }
}
