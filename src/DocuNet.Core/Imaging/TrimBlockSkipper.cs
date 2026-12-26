using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Skips whole blocks of a row for <see cref="RasterImage.Trim"/>: those in which every channel of every pixel is so close to
/// the background that each pixel surely matches. It decides nothing about the other blocks. The default value skips nothing.
/// </summary>
/// <remarks>
/// The block loops are marked <see cref="MethodImplOptions.AggressiveOptimization"/> because a process that trims a few images
/// would otherwise spend its time in their unoptimized first-tier versions.
/// </remarks>
internal readonly struct TrimBlockSkipper
{
    /// <summary>The bytes of a block: three vectors, and whole pixels of 1, 2, 3, 4, 6 or 8 bytes.</summary>
    private const int BlockBytes = 48;

    private readonly bool _enabled;
    private readonly PixelFormat _format;
    private readonly int _bytesPerPixel;

    /// <summary>A block of background pixels in storage order.</summary>
    private readonly Vector128<byte> _background0;
    private readonly Vector128<byte> _background1;
    private readonly Vector128<byte> _background2;

    /// <summary>
    /// The largest difference of each channel, in storage order. One vector is enough: only pixels with alpha have unequal
    /// values here, and they have 2, 4 or 8 bytes.
    /// </summary>
    private readonly Vector128<byte> _tolerance;

    /// <summary>Creates a skipper for rows of <paramref name="format"/>.</summary>
    /// <param name="format">The format of the rows.</param>
    /// <param name="background">The background, with 8-bit channels widened to 16 bits.</param>
    /// <param name="tolerance">The difference up to which a pixel matches even if every channel has it, widened likewise.</param>
    public TrimBlockSkipper(PixelFormat format, Rgba64Color background, ushort tolerance)
    {
        _format = format;
        _bytesPerPixel = format.GetBytesPerPixel();
        if (format == PixelFormat.Mono1)
        {
            _enabled = true;
            _background0 = Vector128.Create((byte)background.G);
            return;
        }

        _enabled = Vector128.IsHardwareAccelerated && (BitConverter.IsLittleEndian || !format.Is16Bit());
        if (!_enabled)
        {
            return;
        }

        // Over a transparent background, transparent pixels match whatever their color, and borders are made of those.
        var tolerances = format.HasAlpha() && background.A == 0
            ? new Rgba64Color(ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, 0)
            : new Rgba64Color(tolerance, tolerance, tolerance, tolerance);
        Span<byte> block = stackalloc byte[BlockBytes];
        FillBlock(block, tolerances);
        _tolerance = Vector128.Create(block);
        FillBlock(block, background);
        _background0 = Vector128.Create(block);
        _background1 = Vector128.Create(block[16..]);
        _background2 = Vector128.Create(block[32..]);
    }

    /// <summary>
    /// The column after the blocks of matching pixels that start at column <paramref name="x"/>, at most
    /// <paramref name="limit"/>. The pixel there may match too.
    /// </summary>
    public int SkipForward(ReadOnlySpan<byte> row, int x, int limit)
    {
        if (!_enabled)
        {
            return x;
        }

        if (_format == PixelFormat.Mono1)
        {
            return SkipMono1Forward(row, x, limit);
        }

        return _format.Is16Bit() ? SkipBlocksForward<ushort>(row, x, limit) : SkipBlocksForward<byte>(row, x, limit);
    }

    /// <summary>
    /// The column before the blocks of matching pixels that end at column <paramref name="x"/>, at least
    /// <paramref name="limit"/>. The pixel there may match too.
    /// </summary>
    public int SkipBackward(ReadOnlySpan<byte> row, int x, int limit)
    {
        if (!_enabled)
        {
            return x;
        }

        if (_format == PixelFormat.Mono1)
        {
            return SkipMono1Backward(row, x, limit);
        }

        return _format.Is16Bit() ? SkipBlocksBackward<ushort>(row, x, limit) : SkipBlocksBackward<byte>(row, x, limit);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SkipBlocksForward<T>(ReadOnlySpan<byte> row, int x, int limit)
    {
        int blockPixels = BlockBytes / _bytesPerPixel;
        while (x < limit)
        {
            int start = Math.Min(x, limit - blockPixels); // the last block overlaps the one before
            if (start < 0 || !BlockMatches<T>(row.Slice(start * _bytesPerPixel, BlockBytes)))
            {
                return x;
            }

            x = start + blockPixels;
        }

        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int SkipBlocksBackward<T>(ReadOnlySpan<byte> row, int x, int limit)
    {
        int blockPixels = BlockBytes / _bytesPerPixel;
        while (x > limit)
        {
            int start = Math.Max(x + 1 - blockPixels, limit + 1); // the last block overlaps the one before
            int offset = start * _bytesPerPixel;
            if (offset > row.Length - BlockBytes || !BlockMatches<T>(row.Slice(offset, BlockBytes)))
            {
                return x;
            }

            x = start - 1;
        }

        return x;
    }

    /// <summary>Whether every channel of the block is within the tolerance.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool BlockMatches<T>(ReadOnlySpan<byte> block)
    {
        Vector128<T> tolerance = _tolerance.As<byte, T>();
        Vector128<T> excess = Excess(Vector128.Create(block), _background0, tolerance)
            | Excess(Vector128.Create(block[16..]), _background1, tolerance)
            | Excess(Vector128.Create(block[32..]), _background2, tolerance);
        return excess == Vector128<T>.Zero;
    }

    /// <summary>How far the difference of each channel exceeds the tolerance, or 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> Excess<T>(Vector128<byte> pixels, Vector128<byte> background, Vector128<T> tolerance)
    {
        Vector128<T> a = pixels.As<byte, T>();
        Vector128<T> b = background.As<byte, T>();
        Vector128<T> difference = Vector128.SubtractSaturate(a, b) | Vector128.SubtractSaturate(b, a);
        return Vector128.SubtractSaturate(difference, tolerance);
    }

    /// <summary>Skips whole bytes; <paramref name="x"/> is a multiple of 8.</summary>
    private int SkipMono1Forward(ReadOnlySpan<byte> row, int x, int limit)
    {
        ReadOnlySpan<byte> bytes = row[(x >> 3)..(limit >> 3)];
        int differing = bytes.IndexOfAnyExcept(_background0[0]);
        return x + (8 * (differing < 0 ? bytes.Length : differing));
    }

    private int SkipMono1Backward(ReadOnlySpan<byte> row, int x, int limit)
    {
        byte background = _background0[0];
        int end = x + 1;
        int bits = end & 7; // the pixels before end in a partial byte: its high bits
        if (bits != 0)
        {
            if (end - bits <= limit || (row[end >> 3] ^ background) >> (8 - bits) != 0)
            {
                return x;
            }

            end -= bits;
        }

        int firstByte = (limit >> 3) + 1; // the first whole byte after limit
        int endByte = end >> 3;
        if (firstByte < endByte)
        {
            end = 8 * (firstByte + row[firstByte..endByte].LastIndexOfAnyExcept(background) + 1);
        }

        return end - 1;
    }

    /// <summary>Repeats a pixel of <paramref name="color"/> over the block.</summary>
    private void FillBlock(Span<byte> block, Rgba64Color color)
    {
        PixelAccess.Write64(block, _format, 0, color);
        for (int i = _bytesPerPixel; i < block.Length; i++)
        {
            block[i] = block[i - _bytesPerPixel];
        }
    }
}
