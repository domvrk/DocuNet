using System.Buffers.Binary;
using DocuNet.Core.Documents;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Gif;

/// <summary>The position and number of entries of a color table within the file (no table when there are no entries).</summary>
internal readonly record struct GifColorTable(int Offset, int Entries);

/// <summary>One image of a GIF, as described by its headers.</summary>
internal sealed record GifFrame
{
    public required int Left { get; init; }

    public required int Top { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required bool Interlaced { get; init; }

    /// <summary>The local color table, or the global one when the frame has none of its own.</summary>
    public required GifColorTable Colors { get; init; }

    /// <summary>The LZW minimum code size, 2..8.</summary>
    public required int MinimumCodeSize { get; init; }

    /// <summary>Where the sub-blocks with the LZW data start.</summary>
    public required int DataOffset { get; init; }

    /// <summary>The color index left undrawn, or -1.</summary>
    public required int TransparentIndex { get; init; }

    /// <summary>The delay and disposal method of the frame's Graphic Control Extension (defaults without one).</summary>
    public required AnimationFrameMetadata Metadata { get; init; }
}

/// <summary>
/// The block structure of a GIF file. The same walk serves decoding and identifying, so both accept the same structure;
/// image data is only skipped, sub-block by sub-block.
/// </summary>
/// <remarks>
/// <para>File layout (integers are little-endian; "sub-blocks" are a length byte and that many bytes, ended by a zero length):</para>
/// <code>
/// "GIF87a" or "GIF89a"
/// logical screen descriptor   width(2) height(2) flags(1) background index(1) aspect ratio(1) [global color table]
/// any number of:
///   0x21 0xF9  graphic control     4 flags(1) delay(2) transparent index(1) 0   (applies to the next image)
///   0x21 0xFF  application         11 "NETSCAPE2.0" then sub-block 1 loops(2)   (repeat count)
///   0x21 ...   comment, plain text, others                                      (skipped)
///   0x2C       image   left(2) top(2) width(2) height(2) flags(1) [local color table] min code size(1) sub-blocks
/// 0x3B         trailer
/// </code>
/// <para>
/// A file that ends right after a complete block, without a trailer, is accepted (some writers omit it); one that ends
/// anywhere else is truncated. Bytes after the trailer are ignored.
/// </para>
/// </remarks>
internal sealed class GifFile
{
    internal const string Fmt = "GIF";

    private const byte ExtensionIntroducer = 0x21;
    private const byte ImageSeparator = 0x2C;
    private const byte Trailer = 0x3B;
    private const byte PlainTextLabel = 0x01;
    private const byte GraphicControlLabel = 0xF9;
    private const byte ApplicationLabel = 0xFF;

    private GifFile(int width, int height)
    {
        Width = width;
        Height = height;
    }

    /// <summary>Width of the logical screen.</summary>
    public int Width { get; }

    /// <summary>Height of the logical screen.</summary>
    public int Height { get; }

    public int FrameCount { get; private set; }

    /// <summary>The frames; empty when they were only counted.</summary>
    public List<GifFrame> Frames { get; } = [];

    /// <summary>The repeat count of the looping extension, or null without one.</summary>
    public int? RepeatCount { get; private set; }

    /// <summary>True when the header starts with a GIF signature of a known version.</summary>
    public static bool HasSignature(ReadOnlySpan<byte> header) => header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8);

    /// <summary>Walks the file, checking its structure and the size and page limits.</summary>
    /// <param name="reader">The reader, at the start of the file.</param>
    /// <param name="limits">The decode limits.</param>
    /// <param name="keepFrames">False to only count the frames.</param>
    /// <exception cref="ImageCodecException">The structure is malformed or truncated, or exceeds a limit.</exception>
    public static async ValueTask<GifFile> ReadAsync(HeaderReader reader, ImageDecodeLimits limits, bool keepFrames)
    {
        reader.ReadAheadWhenSeekable(); // the frames can only be counted by walking to the end
        byte[] header = await reader.ReadAsync(6).ConfigureAwait(false);
        if (!HasSignature(header))
        {
            throw new ImageCodecException("GIF: missing 'GIF87a' or 'GIF89a' signature");
        }

        byte[] screen = await reader.ReadAsync(7).ConfigureAwait(false);
        var file = new GifFile(BinaryPrimitives.ReadUInt16LittleEndian(screen), BinaryPrimitives.ReadUInt16LittleEndian(screen.AsSpan(2)));
        ImageIO.CheckDimensions(file.Width, file.Height, limits, Fmt);
        GifColorTable globalColors = await SkipColorTableAsync(reader, screen[4]).ConfigureAwait(false);

        GraphicControl? control = null;
        byte[] blockType = new byte[1];
        while (await reader.TryReadAsync(blockType).ConfigureAwait(false) && blockType[0] != Trailer)
        {
            switch (blockType[0])
            {
                case ImageSeparator:
                    if (file.FrameCount == limits.MaxPages)
                    {
                        throw ImageCodecException.LimitExceeded($"GIF: more than {limits.MaxPages} frames");
                    }

                    GifFrame frame = await file.ReadImageAsync(reader, limits, globalColors, control).ConfigureAwait(false);
                    file.FrameCount++;
                    if (keepFrames)
                    {
                        file.Frames.Add(frame);
                    }

                    control = null;
                    break;

                case ExtensionIntroducer:
                    control = await file.ReadExtensionAsync(reader, control).ConfigureAwait(false);
                    break;

                default:
                    throw new ImageCodecException($"GIF: unknown block type 0x{blockType[0]:X2}");
            }
        }

        reader.ThrowIfCancellationRequested();
        return file.FrameCount > 0 ? file : throw new ImageCodecException("GIF: the file contains no image");
    }

    private static async ValueTask<GifColorTable> SkipColorTableAsync(HeaderReader reader, byte flags)
    {
        if ((flags & 0x80) == 0)
        {
            return default;
        }

        var table = new GifColorTable((int)reader.Position, 2 << (flags & 7));
        await reader.SkipAsync(table.Entries * 3).ConfigureAwait(false);
        return table;
    }

    /// <remarks>
    /// A frame may overhang the logical screen, or even lie wholly outside it: such files are common in the wild and
    /// other decoders (browsers, Pillow, WIC) accept them, drawing only the part on the screen. The frame's own size is
    /// therefore checked against the dimension limits by itself; as for the logical screen, the buffers that decoding
    /// it needs are only checked by the decoder, so that identifying a file never fails on them.
    /// </remarks>
    private async ValueTask<GifFrame> ReadImageAsync(HeaderReader reader, ImageDecodeLimits limits, GifColorTable globalColors, GraphicControl? control)
    {
        byte[] descriptor = await reader.ReadAsync(9).ConfigureAwait(false);
        int left = BinaryPrimitives.ReadUInt16LittleEndian(descriptor);
        int top = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(2));
        int width = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(4));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(6));
        if (width == 0 || height == 0)
        {
            throw new ImageCodecException($"GIF: frame {FrameCount} ({width}x{height} at {left},{top}) is empty");
        }

        ImageIO.CheckDimensions(width, height, limits, Fmt);

        GifColorTable colors = await SkipColorTableAsync(reader, descriptor[8]).ConfigureAwait(false);
        if (colors.Entries == 0)
        {
            colors = globalColors.Entries > 0
                ? globalColors
                : throw new ImageCodecException($"GIF: frame {FrameCount} has neither a local nor a global color table");
        }

        int minimumCodeSize = (await reader.ReadAsync(1).ConfigureAwait(false))[0];
        if (minimumCodeSize is < GifLzw.MinCodeSize or > GifLzw.MaxCodeSize)
        {
            throw new ImageCodecException($"GIF: invalid LZW minimum code size {minimumCodeSize}");
        }

        int dataOffset = (int)reader.Position;
        await SkipSubBlocksAsync(reader).ConfigureAwait(false);
        return new GifFrame
        {
            Left = left,
            Top = top,
            Width = width,
            Height = height,
            Interlaced = (descriptor[8] & 0x40) != 0,
            Colors = colors,
            MinimumCodeSize = minimumCodeSize,
            DataOffset = dataOffset,
            TransparentIndex = control?.TransparentIndex ?? -1,
            Metadata = control?.Metadata ?? new AnimationFrameMetadata(),
        };
    }

    /// <summary>Reads or skips an extension; returns the graphic control that applies to the next image.</summary>
    private async ValueTask<GraphicControl?> ReadExtensionAsync(HeaderReader reader, GraphicControl? control)
    {
        switch ((await reader.ReadAsync(1).ConfigureAwait(false))[0])
        {
            case GraphicControlLabel:
                byte[] block = await ReadSubBlockAsync(reader).ConfigureAwait(false);
                if (block.Length != 4)
                {
                    throw new ImageCodecException($"GIF: graphic control extension of {block.Length} bytes (expected 4)");
                }

                control = GraphicControl.Parse(block);
                break;

            case ApplicationLabel:
                byte[] application = await ReadSubBlockAsync(reader).ConfigureAwait(false);
                if (application.Length == 0)
                {
                    return control; // that was the block terminator
                }

                if (application.AsSpan().SequenceEqual("NETSCAPE2.0"u8) || application.AsSpan().SequenceEqual("ANIMEXTS1.0"u8))
                {
                    await ReadLoopBlocksAsync(reader).ConfigureAwait(false);
                    return control;
                }

                break;

            case PlainTextLabel:
                control = null; // a graphic control applies to one rendered block, and this is one (though it is not drawn)
                break;

            default:
                break; // comments and unknown extensions
        }

        await SkipSubBlocksAsync(reader).ConfigureAwait(false);
        return control;
    }

    private async ValueTask ReadLoopBlocksAsync(HeaderReader reader)
    {
        while (await ReadSubBlockAsync(reader).ConfigureAwait(false) is { Length: > 0 } block)
        {
            if (block.Length >= 3 && (block[0] & 7) == 1)
            {
                RepeatCount = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(1));
            }
        }
    }

    /// <summary>Reads one sub-block; it is empty when it is the block terminator.</summary>
    private static async ValueTask<byte[]> ReadSubBlockAsync(HeaderReader reader)
    {
        reader.ThrowIfCancellationRequested();
        int length = (await reader.ReadAsync(1).ConfigureAwait(false))[0];
        return length == 0 ? [] : await reader.ReadAsync(length).ConfigureAwait(false);
    }

    /// <summary>Skips sub-blocks up to and including the block terminator.</summary>
    private static async ValueTask SkipSubBlocksAsync(HeaderReader reader)
    {
        byte[] length = new byte[1];
        do
        {
            reader.ThrowIfCancellationRequested();
            if (!await reader.TryReadAsync(length).ConfigureAwait(false))
            {
                throw reader.Truncated();
            }

            await reader.SkipAsync(length[0]).ConfigureAwait(false);
        }
        while (length[0] != 0);
    }

    private sealed record GraphicControl(int TransparentIndex, AnimationFrameMetadata Metadata)
    {
        public static GraphicControl Parse(ReadOnlySpan<byte> block)
        {
            int disposal = (block[0] >> 2) & 7;
            return new GraphicControl(
                (block[0] & 1) != 0 ? block[3] : -1,
                new AnimationFrameMetadata
                {
                    Delay = TimeSpan.FromMilliseconds(BinaryPrimitives.ReadUInt16LittleEndian(block[1..]) * 10L),

                    // 4..7 are reserved.
                    DisposalMethod = disposal <= (int)FrameDisposalMethod.RestoreToPrevious
                        ? (FrameDisposalMethod)disposal
                        : FrameDisposalMethod.Unspecified,
                });
        }
    }
}
