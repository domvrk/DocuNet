using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;

namespace DocuNet.Imaging.Internal;

/// <summary>
/// Zlib-compresses the rows of one large image in independent blocks, on several cores, into one ordinary zlib stream
/// (RFC 1950).
/// </summary>
/// <remarks>
/// Each block is compressed on its own and ends with a sync flush, which completes its last byte, so the blocks can simply
/// be joined; only the last one has the final deflate block. The checksum of the whole is combined from those of the blocks.
/// The result depends only on the rows, never on the number of cores or on timing.
/// </remarks>
internal static class ParallelDeflate
{
    /// <summary>
    /// The size of a block before compression (whole rows, at least one). Matches cannot reach back into the previous
    /// block, which makes photographs up to 0.7 % larger. An image that does not fill two blocks is not split.
    /// </summary>
    internal const int BlockBytes = 512 * 1024;

    /// <summary>
    /// The same for a nearly blank image, which shrinks to so little that the 30 bytes or so each block adds would show in
    /// the size.
    /// </summary>
    internal const int BlankBlockBytes = 4 * BlockBytes;

    private const int ZlibHeaderBytes = 2;
    private const int ChecksumBytes = 4;

    /// <summary>How much is compressed between two cancellation checks.</summary>
    private const int WriteBytes = 64 * 1024;

    private const int ProbeRows = 8;

    /// <summary>The number of images being compressed in blocks now, in the whole process.</summary>
    private static int s_activeImages;

    /// <summary>Writes the rows from <paramref name="startRow"/> to before <paramref name="endRow"/> to <paramref name="destination"/>.</summary>
    /// <remarks>Called on several threads at once, each with its own <paramref name="scratch"/>.</remarks>
    internal delegate void RowReader<in TScratch>(int startRow, int endRow, TScratch scratch, Span<byte> destination);

    /// <summary>
    /// Compresses all rows, or returns null if the image is too small to split: it should go through a single stream.
    /// </summary>
    /// <param name="rowBytes">The bytes of one row.</param>
    /// <param name="rowCount">The number of rows.</param>
    /// <param name="maxWorkers">
    /// The most threads to use, including the calling one. Fewer are used if their buffers would exceed the image, see
    /// <see cref="LimitWorkers"/>. It does not affect the result.
    /// </param>
    /// <param name="scratchBytes">The size of what <paramref name="createScratch"/> makes.</param>
    /// <param name="createScratch">Makes what one thread needs to read rows.</param>
    /// <param name="readRows">Supplies the rows.</param>
    /// <param name="cancellationToken">Checked every 64 KB.</param>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static byte[]? TryCompress<TScratch>(
        int rowBytes,
        int rowCount,
        int maxWorkers,
        long scratchBytes,
        Func<TScratch> createScratch,
        RowReader<TScratch> readRows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSplit(rowBytes, rowCount, BlockBytes))
        {
            return null;
        }

        int blockBytes = BlockBytes;
        if (IsNearlyBlank(rowBytes, rowCount, createScratch, readRows, cancellationToken))
        {
            blockBytes = BlankBlockBytes;
            if (!IsSplit(rowBytes, rowCount, blockBytes))
            {
                return null;
            }
        }

        int rowsPerBlock = RowsPerBlock(rowBytes, blockBytes);
        var blocks = new Block[((rowCount - 1) / rowsPerBlock) + 1];
        int workers = LimitWorkers(maxWorkers, rowBytes, rowCount, blockBytes, scratchBytes);

        // Images compressed at the same time share the cores, so that many callers do not flood the thread pool.
        int activeImages = Interlocked.Increment(ref s_activeImages);
        try
        {
            ForEach(
                blocks.Length,
                Math.Min(workers, Environment.ProcessorCount / activeImages),
                () => new Worker<TScratch>(createScratch(), GC.AllocateUninitializedArray<byte>(rowsPerBlock * rowBytes)),
                (i, worker) =>
                {
                    int startRow = i * rowsPerBlock;
                    int endRow = (int)Math.Min(rowCount, (long)startRow + rowsPerBlock);
                    Span<byte> rows = worker.Rows.AsSpan(0, (endRow - startRow) * rowBytes);
                    readRows(startRow, endRow, worker.Scratch, rows);
                    blocks[i] = CompressBlock(rows, worker.Output, isFirst: i == 0, isLast: i == blocks.Length - 1, cancellationToken);
                },
                cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref s_activeImages);
        }

        return Join(blocks);
    }

    /// <summary>
    /// The number of threads, at least one and at most <paramref name="maxWorkers"/>, whose buffers together take no more
    /// than the uncompressed image. Each thread holds a whole block of rows and its scratch.
    /// </summary>
    /// <param name="maxWorkers">The most threads to use.</param>
    /// <param name="rowBytes">The bytes of one row.</param>
    /// <param name="rowCount">The number of rows.</param>
    /// <param name="blockBytes">The nominal block size. The real one is a whole number of rows, at least one.</param>
    /// <param name="scratchBytes">The bytes each thread needs to read rows.</param>
    internal static int LimitWorkers(int maxWorkers, int rowBytes, int rowCount, int blockBytes, long scratchBytes)
    {
        long workerBytes = ((long)RowsPerBlock(rowBytes, blockBytes) * rowBytes) + scratchBytes;
        return (int)Math.Max(1, Math.Min(maxWorkers, (long)rowBytes * rowCount / workerBytes));
    }

    /// <summary>
    /// Runs <paramref name="body"/> for 0 to <paramref name="count"/> - 1 on at most <paramref name="maxWorkers"/> threads,
    /// passing it an object made by <paramref name="createWorker"/> that no other thread uses at the same time.
    /// If it throws, that exception is rethrown as it is, not wrapped in an <see cref="AggregateException"/>.
    /// Once <paramref name="cancellationToken"/> is cancelled, no further items are started.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal static void ForEach<TWorker>(
        int count, int maxWorkers, Func<TWorker> createWorker, Action<int, TWorker> body, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxWorkers <= 1)
        {
            TWorker worker = createWorker();
            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                body(i, worker);
            }

            return;
        }

        try
        {
            // The calling thread takes part, so this completes even when the thread pool has no thread to spare.
            Parallel.For(
                0,
                count,
                new ParallelOptions { MaxDegreeOfParallelism = maxWorkers, CancellationToken = cancellationToken },
                createWorker,
                (i, _, worker) =>
                {
                    cancellationToken.ThrowIfCancellationRequested(); // the loop itself checks only between ranges of items
                    body(i, worker);
                    return worker;
                },
                _ => { });
        }
        catch (AggregateException ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
        }
    }

    /// <summary>
    /// The Adler-32 checksum (RFC 1950 §8.2) of two joined pieces of data, given the checksum of each and the length of the
    /// second one.
    /// </summary>
    internal static uint CombineAdler32(uint first, uint second, long secondLength)
    {
        // With A = 1 + sum of the bytes and B = sum of all intermediate values of A, joining adds the first piece's sum
        // (A1 - 1) to A, and to each of the intermediate values of the second piece.
        const ulong Mod = 65521;
        ulong sumOfFirst = (first & 0xFFFF) + Mod - 1;
        ulong a = (sumOfFirst + (second & 0xFFFF)) % Mod;
        ulong b = ((first >> 16) + (second >> 16) + ((ulong)secondLength % Mod * sumOfFirst)) % Mod;
        return (uint)((b << 16) | a);
    }

    private static int RowsPerBlock(int rowBytes, int blockBytes) => Math.Max(1, blockBytes / rowBytes);

    private static bool IsSplit(int rowBytes, int rowCount, int blockBytes) =>
        (long)rowBytes * rowCount >= 2 * blockBytes && rowCount > RowsPerBlock(rowBytes, blockBytes);

    /// <summary>True if a few rows, spread over the whole image and under 1 % of it, shrink to less than 1/128.</summary>
    private static bool IsNearlyBlank<TScratch>(
        int rowBytes, int rowCount, Func<TScratch> createScratch, RowReader<TScratch> readRows, CancellationToken cancellationToken)
    {
        int count = Math.Min(ProbeRows, rowCount / 128);
        if (count == 0)
        {
            return false;
        }

        TScratch scratch = createScratch();
        byte[] sample = new byte[count * rowBytes];
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int y = (int)(((2L * i) + 1) * rowCount / (2 * count)); // the middle of each of count equal parts
            readRows(y, y + 1, scratch, sample.AsSpan(i * rowBytes, rowBytes));
        }

        return ImageIO.ZlibCompress(sample, cancellationToken).Length < sample.Length / 128;
    }

    private static Block CompressBlock(ReadOnlySpan<byte> rows, MemoryStream output, bool isFirst, bool isLast, CancellationToken cancellationToken)
    {
        output.SetLength(0);
        int end;
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int offset = 0; offset < rows.Length; offset += WriteBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                zlib.Write(rows.Slice(offset, Math.Min(WriteBytes, rows.Length - offset)));
            }

            // A sync flush, after which the next block can follow.
            zlib.Flush();
            end = (int)output.Length;
        }

        // Closing the stream has added the final deflate block and the checksum of this block. Only the last block keeps
        // the former, and only the first one its zlib header.
        ReadOnlySpan<byte> stream = output.GetBuffer().AsSpan(0, (int)output.Length);
        uint adler = BinaryPrimitives.ReadUInt32BigEndian(stream[^ChecksumBytes..]);
        int start = isFirst ? 0 : ZlibHeaderBytes;
        end = isLast ? stream.Length - ChecksumBytes : end;
        return new Block(stream[start..end].ToArray(), adler, rows.Length);
    }

    private static byte[] Join(Block[] blocks)
    {
        long total = blocks.Sum(block => (long)block.Data.Length) + ChecksumBytes;
        if (total > Array.MaxLength)
        {
            throw new IOException("The compressed image is too large.");
        }

        byte[] result = GC.AllocateUninitializedArray<byte>((int)total);
        int position = 0;
        uint adler = 1; // the checksum of no data
        foreach (Block block in blocks)
        {
            block.Data.CopyTo(result, position);
            position += block.Data.Length;
            adler = CombineAdler32(adler, block.Adler32, block.Length);
        }

        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(position), adler);
        return result;
    }

    /// <summary>The buffers of one thread, reused from block to block.</summary>
    private sealed class Worker<TScratch>(TScratch scratch, byte[] rows)
    {
        public TScratch Scratch { get; } = scratch;

        public byte[] Rows { get; } = rows;

        public MemoryStream Output { get; } = new();
    }

    /// <summary>A compressed block.</summary>
    /// <param name="Data">The bytes it adds to the zlib stream.</param>
    /// <param name="Adler32">The checksum of the uncompressed block.</param>
    /// <param name="Length">The uncompressed length.</param>
    private readonly record struct Block(byte[] Data, uint Adler32, int Length);
}
