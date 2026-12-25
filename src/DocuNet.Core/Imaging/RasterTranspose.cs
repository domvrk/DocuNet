using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Writes the columns of an image as rows: the pixel moves behind quarter turns, the transpose and the transverse.
/// A walk down one source column touches a new cache line for every pixel, so the pixels move in blocks of 8 x 8 instead.
/// The result does not depend on the order, the vector support or the number of threads.
/// </summary>
internal static class RasterTranspose
{
    /// <summary>Pixels per side of a block.</summary>
    private const int BlockSize = 8;

    /// <summary>
    /// Source columns (destination rows) handled together, so that the cache lines of a source row that several blocks
    /// share are still cached for the next block.
    /// </summary>
    private const int BandSize = 512;

    /// <summary>Most bytes in each of the 8 rows of the tile that collects the blocks: it stays in the first-level cache.</summary>
    private const int TileRowBytes = 2048;

    /// <summary>Pixels from which several threads share the work; one thread moves fewer in about 2 ms.</summary>
    private const int ParallelThreshold = 2_000_000;

    /// <summary>
    /// Fills <paramref name="dst"/>, an image of <paramref name="height"/> x <paramref name="width"/> pixels, so that
    /// each of its rows is one column of <paramref name="src"/>. Destination row dy is column dy, or column
    /// <c>width - 1 - dy</c> when <paramref name="fromRight"/> is set, read top-down, or bottom-up when
    /// <paramref name="bottomUp"/> is set. The padding bits of 1-bit destination rows are zero.
    /// </summary>
    public static void Transpose(byte[] src, byte[] dst, int width, int height, int bitsPerPixel, bool fromRight, bool bottomUp)
    {
        switch (bitsPerPixel)
        {
            case 1:
                TransposeBits(src, dst, width, height, fromRight, bottomUp);
                break;
            case 8:
                TransposePixels<byte>(src, dst, width, height, fromRight, bottomUp);
                break;
            case 16:
                TransposePixels<ushort>(src, dst, width, height, fromRight, bottomUp);
                break;
            case 24:
                TransposePixels<Pixel24>(src, dst, width, height, fromRight, bottomUp);
                break;
            case 32:
                TransposePixels<uint>(src, dst, width, height, fromRight, bottomUp);
                break;
            case 48:
                TransposePixels<Pixel48>(src, dst, width, height, fromRight, bottomUp);
                break;
            default:
                TransposePixels<ulong>(src, dst, width, height, fromRight, bottomUp);
                break;
        }
    }

    private static void TransposePixels<T>(byte[] src, byte[] dst, int width, int height, bool fromRight, bool bottomUp)
        where T : unmanaged
    {
        if ((long)width * height < ParallelThreshold)
        {
            TransposeColumns<T>(src, dst, width, height, fromRight, bottomUp, 0, width);
            return;
        }

        // Each thread takes whole blocks of source columns, which are rows of its own in the destination.
        int dstWidth = height;
        ParallelRows.ForRange(dstWidth, width, (start, end) => TransposeColumns<T>(
            src, dst, width, height, fromRight, bottomUp,
            start / BlockSize * BlockSize, end == width ? width : end / BlockSize * BlockSize));
    }

    /// <summary>Moves the source columns from <paramref name="startX"/> up to <paramref name="endX"/>, a band at a time.</summary>
    private static void TransposeColumns<T>(
        byte[] src, byte[] dst, int width, int height, bool fromRight, bool bottomUp, int startX, int endX)
        where T : unmanaged
    {
        int bandX = startX;
        while (bandX < endX)
        {
            int bandEnd = bandX + Math.Min(BandSize, endX - bandX);
            TransposeBand<T>(src, dst, width, height, fromRight, bottomUp, bandX, bandEnd);
            bandX = bandEnd;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransposeBand<T>(
        byte[] src, byte[] dst, int width, int height, bool fromRight, bool bottomUp, int startX, int endX)
        where T : unmanaged
    {
        ReadOnlySpan<T> srcPixels = MemoryMarshal.Cast<byte, T>(src);
        Span<T> dstPixels = MemoryMarshal.Cast<byte, T>(dst.AsSpan());
        int srcStep = bottomUp ? -width : width;

        // The blocks of up to 8 source columns are collected in a tile on the stack, one row per column. The result is
        // mostly new memory that no cache holds, so it is written in whole runs and never revisited.
        int tileLength = TileRowBytes / Unsafe.SizeOf<T>() / BlockSize * BlockSize;
        int tileStride = Math.Min(tileLength, height) + BlockSize;
        Span<T> tile = stackalloc T[BlockSize * tileStride];
        Span<byte> tileBytes = MemoryMarshal.AsBytes(tile);

        // x is the source column and y the destination column.
        int tileY = 0;
        while (tileY < height)
        {
            int length = Math.Min(tileLength, height - tileY);
            for (int x = startX; x < endX; x += BlockSize)
            {
                int columns = Math.Min(BlockSize, endX - x);
                int s = ((bottomUp ? height - 1 - tileY : tileY) * width) + x;
                int blockRows = length / BlockSize * BlockSize;
                int done = 0;
                if (typeof(T) == typeof(byte) && columns == BlockSize)
                {
                    TransposeBytes(src, s, srcStep, tileBytes, tileStride, blockRows);
                    done = blockRows;
                }
                else if (typeof(T) == typeof(Pixel24) && Vector128.IsHardwareAccelerated && x + BlockSize + 2 <= endX)
                {
                    // Two more source pixels, and the spare ones at the end of each tile row, keep the vectors inside.
                    TransposePixels24(src, s * 3, srcStep * 3, tileBytes, tileStride * 3, blockRows);
                    done = blockRows;
                }

                for (int t = done; t < length; t += BlockSize)
                {
                    int rows = Math.Min(BlockSize, length - t);
                    for (int i = 0; i < columns; i++)
                    {
                        Span<T> run = tile.Slice(t + (i * tileStride), rows);
                        int from = s + (t * srcStep) + i;
                        for (int j = 0; j < run.Length; j++, from += srcStep)
                        {
                            run[j] = srcPixels[from];
                        }
                    }
                }

                for (int i = 0; i < columns; i++)
                {
                    int dstRow = fromRight ? width - 1 - x - i : x + i;
                    tile.Slice(i * tileStride, length).CopyTo(dstPixels.Slice((dstRow * height) + tileY, length));
                }
            }

            tileY += length;
        }
    }

    /// <summary>Moves 8 columns of <paramref name="rows"/> bytes, a multiple of 8, into the tile.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransposeBytes(ReadOnlySpan<byte> src, int s, int srcStep, Span<byte> tile, int tileStep, int rows)
    {
        for (int t = 0; t < rows; t += BlockSize)
        {
            TransposeBytes8x8(src, s + (t * srcStep), srcStep, tile, t, tileStep);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposeBytes8x8(ReadOnlySpan<byte> src, int s, int srcStep, Span<byte> dst, int d, int dstStep)
    {
        ulong r0 = ReadUInt64(src, s);
        ulong r1 = ReadUInt64(src, s + srcStep);
        ulong r2 = ReadUInt64(src, s + (2 * srcStep));
        ulong r3 = ReadUInt64(src, s + (3 * srcStep));
        ulong r4 = ReadUInt64(src, s + (4 * srcStep));
        ulong r5 = ReadUInt64(src, s + (5 * srcStep));
        ulong r6 = ReadUInt64(src, s + (6 * srcStep));
        ulong r7 = ReadUInt64(src, s + (7 * srcStep));

        // Swap the off-diagonal quarters of the block, then of each quarter, then of each 2 x 2 bytes.
        (r0, r4) = SwapParts(r0, r4, 32, 0x00000000FFFFFFFF);
        (r1, r5) = SwapParts(r1, r5, 32, 0x00000000FFFFFFFF);
        (r2, r6) = SwapParts(r2, r6, 32, 0x00000000FFFFFFFF);
        (r3, r7) = SwapParts(r3, r7, 32, 0x00000000FFFFFFFF);
        (r0, r2) = SwapParts(r0, r2, 16, 0x0000FFFF0000FFFF);
        (r1, r3) = SwapParts(r1, r3, 16, 0x0000FFFF0000FFFF);
        (r4, r6) = SwapParts(r4, r6, 16, 0x0000FFFF0000FFFF);
        (r5, r7) = SwapParts(r5, r7, 16, 0x0000FFFF0000FFFF);
        (r0, r1) = SwapParts(r0, r1, 8, 0x00FF00FF00FF00FF);
        (r2, r3) = SwapParts(r2, r3, 8, 0x00FF00FF00FF00FF);
        (r4, r5) = SwapParts(r4, r5, 8, 0x00FF00FF00FF00FF);
        (r6, r7) = SwapParts(r6, r7, 8, 0x00FF00FF00FF00FF);

        WriteUInt64(dst, d, r0);
        WriteUInt64(dst, d + dstStep, r1);
        WriteUInt64(dst, d + (2 * dstStep), r2);
        WriteUInt64(dst, d + (3 * dstStep), r3);
        WriteUInt64(dst, d + (4 * dstStep), r4);
        WriteUInt64(dst, d + (5 * dstStep), r5);
        WriteUInt64(dst, d + (6 * dstStep), r6);
        WriteUInt64(dst, d + (7 * dstStep), r7);
    }

    /// <summary>Moves 8 columns of <paramref name="rows"/> pixels of 3 bytes, a multiple of 8, into the tile.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransposePixels24(ReadOnlySpan<byte> src, int s, int srcStep, Span<byte> tile, int tileStep, int rows)
    {
        for (int t = 0; t < rows; t += 4)
        {
            for (int i = 0; i < BlockSize; i += 4)
            {
                TransposePixels24x4x4(src, s + (t * srcStep) + (i * 3), srcStep, tile, (i * tileStep) + (t * 3), tileStep);
            }
        }
    }

    /// <summary>
    /// Moves 4 x 4 pixels of 3 bytes. Every load and store is 16 bytes long, 4 more than the pixels need; the stores put
    /// zeros in those 4 bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TransposePixels24x4x4(ReadOnlySpan<byte> src, int s, int srcStep, Span<byte> dst, int d, int dstStep)
    {
        Vector128<ulong> r0 = ReadPixels24(src, s);
        Vector128<ulong> r1 = ReadPixels24(src, s + srcStep);
        Vector128<ulong> r2 = ReadPixels24(src, s + (2 * srcStep));
        Vector128<ulong> r3 = ReadPixels24(src, s + (3 * srcStep));

        (r0, r1) = SwapParts(r0, r1);
        (r2, r3) = SwapParts(r2, r3);

        WritePixels24(dst, d, LowerHalves(r0, r2));
        WritePixels24(dst, d + dstStep, LowerHalves(r1, r3));
        WritePixels24(dst, d + (2 * dstStep), UpperHalves(r0, r2));
        WritePixels24(dst, d + (3 * dstStep), UpperHalves(r1, r3));
    }

    /// <summary>
    /// Moves a 1-bit image in blocks of 8 x 8 pixels, one byte per row on both sides. Pixels past the right and bottom
    /// edges read as zero and are not written, so no padding bit reaches the destination.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TransposeBits(ReadOnlySpan<byte> src, Span<byte> dst, int width, int height, bool fromRight, bool bottomUp)
    {
        int srcStride = (width + 7) / 8;
        int dstStride = (height + 7) / 8;
        int srcStep = bottomUp ? -srcStride : srcStride;
        int dstStep = fromRight ? -dstStride : dstStride;
        for (int y = 0; y < height; y += BlockSize)
        {
            int rows = Math.Min(BlockSize, height - y);
            int firstRow = (bottomUp ? height - 1 - y : y) * srcStride;
            for (int x = 0; x < width; x += BlockSize)
            {
                ulong block = 0;
                int s = firstRow + (x / 8);
                for (int i = 0; i < rows; i++, s += srcStep)
                {
                    block |= (ulong)src[s] << (56 - (8 * i));
                }

                block = TransposeBits8x8(block);
                int d = ((fromRight ? width - 1 - x : x) * dstStride) + (y / 8);
                int columns = Math.Min(BlockSize, width - x);
                for (int i = 0; i < columns; i++, d += dstStep)
                {
                    dst[d] = (byte)(block >> (56 - (8 * i)));
                }
            }
        }
    }

    /// <summary>Transposes 8 x 8 bits, one row per byte with the first row in the top byte, by swapping ever smaller parts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong TransposeBits8x8(ulong block)
    {
        ulong change = (block ^ (block >> 28)) & 0x00000000F0F0F0F0;
        block ^= change ^ (change << 28);
        change = (block ^ (block >> 14)) & 0x0000CCCC0000CCCC;
        block ^= change ^ (change << 14);
        change = (block ^ (block >> 7)) & 0x00AA00AA00AA00AA;
        return block ^ change ^ (change << 7);
    }

    /// <summary>Swaps the parts of <paramref name="a"/> above the masked ones with the masked parts of <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (ulong A, ulong B) SwapParts(ulong a, ulong b, int shift, ulong mask)
    {
        ulong change = ((a >> shift) ^ b) & mask;
        return (a ^ (change << shift), b ^ change);
    }

    /// <summary>Swaps the upper 32 bits of each half of <paramref name="a"/> with the lower 32 bits of that half of <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector128<ulong> A, Vector128<ulong> B) SwapParts(Vector128<ulong> a, Vector128<ulong> b)
    {
        Vector128<ulong> change = ((a >> 32) ^ b) & Vector128.Create(0x00000000FFFFFFFFUL);
        return (a ^ (change << 32), b ^ change);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> LowerHalves(Vector128<ulong> a, Vector128<ulong> b) =>
        Vector128.ConditionalSelect(Vector128.Create(ulong.MaxValue, 0), a, Vector128.Shuffle(b, Vector128.Create(0UL, 0)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> UpperHalves(Vector128<ulong> a, Vector128<ulong> b) =>
        Vector128.ConditionalSelect(Vector128.Create(ulong.MaxValue, 0), Vector128.Shuffle(a, Vector128.Create(1UL, 1)), b);

    /// <summary>Loads 16 bytes and spreads the first 4 pixels over 32 bits each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ulong> ReadPixels24(ReadOnlySpan<byte> src, int offset) =>
        Vector128.Shuffle(
            Vector128.Create(src.Slice(offset, 16)),
            Vector128.Create((byte)0, 1, 2, 0xFF, 3, 4, 5, 0xFF, 6, 7, 8, 0xFF, 9, 10, 11, 0xFF)).AsUInt64();

    /// <summary>Packs 4 pixels of 32 bits each into 12 bytes and stores them with 4 zero bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePixels24(Span<byte> dst, int offset, Vector128<ulong> pixels) =>
        Vector128.Shuffle(
            pixels.AsByte(),
            Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 0xFF, 0xFF, 0xFF, 0xFF)).CopyTo(dst.Slice(offset, 16));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUInt64(ReadOnlySpan<byte> src, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(src[offset..]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUInt64(Span<byte> dst, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(dst[offset..], value);

    /// <summary>A pixel of 3 bytes, to move it as one value.</summary>
    private readonly record struct Pixel24(byte First, byte Second, byte Third);

    /// <summary>A pixel of 6 bytes, to move it as one value.</summary>
    private readonly record struct Pixel48(ushort First, ushort Second, ushort Third);
}
