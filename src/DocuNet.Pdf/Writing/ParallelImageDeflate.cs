using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// Zlib-compresses the samples of one large image in independent chunks of rows, on several cores, into one ordinary zlib
/// stream (RFC 1950).
/// </summary>
/// <remarks>
/// Each chunk is compressed on its own and ends with a sync flush, which completes its last byte, so the chunks can simply be
/// joined; only the last one has the final block. The checksum of the whole is combined from those of the chunks.
/// The result depends only on the image and the compression level, never on the number of cores or on timing.
/// </remarks>
internal static class ParallelImageDeflate
{
    /// <summary>
    /// The size of a chunk before compression (whole rows, at least one). Matches cannot reach back into the previous
    /// chunk, which makes photographs up to 0.7 % larger. An image that does not fill two chunks goes through a single stream.
    /// </summary>
    internal const int ChunkBytes = 512 * 1024;

    /// <summary>The same for rows stored without a predictor, where matches with earlier rows save more.</summary>
    internal const int UnpredictedChunkBytes = 1024 * 1024;

    private const int ZlibHeaderBytes = 2;
    private const int ChecksumBytes = 4;

    /// <summary>Rows are filtered into a buffer of this size, so a worker needs little memory however wide the rows are.</summary>
    private const int BufferBytes = 64 * 1024;

    private const int ProbeSlices = 64;
    private const int ProbeSliceBytes = 512;

    /// <summary>The number of images being compressed in chunks now, in the whole process.</summary>
    private static int s_activeImages;

    /// <summary>
    /// Compresses the pixels of <paramref name="samples"/>, or returns false if they should go through a single stream: a
    /// small image, one that is stored uncompressed, or one that is nearly blank.
    /// </summary>
    /// <param name="samples">The image; every byte of its rows is stored.</param>
    /// <param name="predictUp">Whether each row is stored as PNG filter type 2 ("Up"), after a byte with that number.</param>
    /// <param name="level">The compression level.</param>
    /// <param name="maxWorkers">The most threads to use, including the calling one. It does not affect the result.</param>
    /// <param name="compressed">The zlib stream.</param>
    public static bool TryCompress(RasterImage samples, bool predictUp, CompressionLevel level, int maxWorkers, out byte[] compressed)
    {
        compressed = [];
        int storedRowBytes = samples.Stride + (predictUp ? 1 : 0);
        int chunkBytes = predictUp ? ChunkBytes : UnpredictedChunkBytes;
        int rowsPerChunk = Math.Max(1, chunkBytes / storedRowBytes);
        int chunkCount = (int)(((long)samples.Height + rowsPerChunk - 1) / rowsPerChunk);
        if (level == CompressionLevel.NoCompression
            || (long)storedRowBytes * samples.Height < 2 * chunkBytes
            || chunkCount == 1
            || IsNearlyBlank(samples, predictUp, level))
        {
            return false;
        }

        // Images compressed at the same time share the cores, so that many callers do not flood the thread pool.
        var chunks = new Chunk[chunkCount];
        int activeImages = Interlocked.Increment(ref s_activeImages);
        try
        {
            ForEach(chunkCount, maxWorkers / activeImages, () => new Scratch(), (i, scratch) =>
            {
                int startRow = i * rowsPerChunk;
                int endRow = (int)Math.Min(samples.Height, (long)startRow + rowsPerChunk);
                chunks[i] = CompressChunk(samples, predictUp, level, scratch, startRow, endRow, isFirst: i == 0, isLast: i == chunkCount - 1);
            });
        }
        finally
        {
            Interlocked.Decrement(ref s_activeImages);
        }

        compressed = Join(chunks);
        return true;
    }

    /// <summary>
    /// Runs <paramref name="body"/> for 0 to <paramref name="count"/> - 1 on at most <paramref name="maxWorkers"/> threads,
    /// passing it an object made by <paramref name="createScratch"/> that no other thread uses at the same time.
    /// If it throws, that exception is rethrown as it is, not wrapped in an <see cref="AggregateException"/>.
    /// </summary>
    internal static void ForEach<TScratch>(int count, int maxWorkers, Func<TScratch> createScratch, Action<int, TScratch> body)
    {
        if (maxWorkers <= 1)
        {
            TScratch scratch = createScratch();
            for (int i = 0; i < count; i++)
            {
                body(i, scratch);
            }

            return;
        }

        try
        {
            // The calling thread takes part, so this completes even when the thread pool has no thread to spare.
            Parallel.For(
                0,
                count,
                new ParallelOptions { MaxDegreeOfParallelism = maxWorkers },
                createScratch,
                (i, _, scratch) =>
                {
                    body(i, scratch);
                    return scratch;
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

    /// <summary>
    /// True if a small sample, spread over the whole image, shrinks to less than 1/64. Such an image compresses quickly
    /// anyway, to so little that the few dozen bytes each chunk adds would show in the size.
    /// </summary>
    private static bool IsNearlyBlank(RasterImage samples, bool predictUp, CompressionLevel level)
    {
        int rowBytes = samples.Stride;
        int sliceBytes = Math.Min(ProbeSliceBytes, rowBytes);
        byte[] sample = new byte[ProbeSlices * sliceBytes];
        for (int i = 0; i < ProbeSlices; i++)
        {
            // Rows from top to bottom; 37 is coprime to 64, so the columns take every position once, scattered.
            int y = (int)((long)i * (samples.Height - 1) / (ProbeSlices - 1));
            int x = (int)((long)(i * 37 % ProbeSlices) * (rowBytes - sliceBytes) / (ProbeSlices - 1));
            Span<byte> slice = sample.AsSpan(i * sliceBytes, sliceBytes);
            if (predictUp)
            {
                PdfDocumentBuilder.FilterUp(samples.ReadOnlyData, rowBytes, y, x, slice);
            }
            else
            {
                samples.ReadOnlyData.Slice((y * rowBytes) + x, sliceBytes).CopyTo(slice);
            }
        }

        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(sample);
        }

        return output.Length < sample.Length / 64;
    }

    private static Chunk CompressChunk(
        RasterImage samples, bool predictUp, CompressionLevel level, Scratch scratch, int startRow, int endRow, bool isFirst, bool isLast)
    {
        MemoryStream output = scratch.Output;
        output.SetLength(0);
        int end;
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            if (predictUp)
            {
                WriteUpPredicted(zlib, scratch.Rows, samples.ReadOnlyData, samples.Stride, startRow, endRow);
            }
            else
            {
                zlib.Write(samples.ReadOnlyData[(startRow * samples.Stride)..(endRow * samples.Stride)]);
            }

            // A sync flush, after which the next chunk can follow.
            zlib.Flush();
            end = (int)output.Length;
        }

        // Closing the stream has added the final block and the checksum of this chunk. Only the last chunk keeps that block,
        // and only the first one its zlib header.
        ReadOnlySpan<byte> stream = output.GetBuffer().AsSpan(0, (int)output.Length);
        uint adler = BinaryPrimitives.ReadUInt32BigEndian(stream[^ChecksumBytes..]);
        int start = isFirst ? 0 : ZlibHeaderBytes;
        end = isLast ? stream.Length - ChecksumBytes : end;
        long length = (long)(endRow - startRow) * (samples.Stride + (predictUp ? 1 : 0));
        return new Chunk(stream[start..end].ToArray(), adler, length);
    }

    private static void WriteUpPredicted(ZLibStream zlib, byte[] buffer, ReadOnlySpan<byte> samples, int rowBytes, int startRow, int endRow)
    {
        int used = 0;
        for (int y = startRow; y < endRow; y++)
        {
            if (used == buffer.Length)
            {
                zlib.Write(buffer);
                used = 0;
            }

            buffer[used++] = 2; // the filter type
            int x = 0;
            while (x < rowBytes)
            {
                if (used == buffer.Length)
                {
                    zlib.Write(buffer);
                    used = 0;
                }

                int count = Math.Min(rowBytes - x, buffer.Length - used);
                PdfDocumentBuilder.FilterUp(samples, rowBytes, y, x, buffer.AsSpan(used, count));
                used += count;
                x += count;
            }
        }

        zlib.Write(buffer, 0, used);
    }

    private static byte[] Join(Chunk[] chunks)
    {
        long total = chunks.Sum(chunk => (long)chunk.Data.Length) + ChecksumBytes;
        if (total > Array.MaxLength)
        {
            throw new IOException("The compressed image is too large.");
        }

        byte[] result = GC.AllocateUninitializedArray<byte>((int)total);
        int position = 0;
        uint adler = 1; // the checksum of no data
        foreach (Chunk chunk in chunks)
        {
            chunk.Data.CopyTo(result, position);
            position += chunk.Data.Length;
            adler = CombineAdler32(adler, chunk.Adler32, chunk.Length);
        }

        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(position), adler);
        return result;
    }

    /// <summary>The buffers of one worker, reused from chunk to chunk.</summary>
    private sealed class Scratch
    {
        public byte[] Rows { get; } = new byte[BufferBytes];

        public MemoryStream Output { get; } = new();
    }

    /// <summary>A compressed chunk.</summary>
    /// <param name="Data">The bytes it adds to the zlib stream.</param>
    /// <param name="Adler32">The checksum of the uncompressed chunk.</param>
    /// <param name="Length">The uncompressed length.</param>
    private readonly record struct Chunk(byte[] Data, uint Adler32, long Length);
}
