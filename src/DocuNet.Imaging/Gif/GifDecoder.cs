using System.Runtime.InteropServices;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Gif;

/// <summary>Decodes a GIF file held in memory, compositing its frames onto the logical screen.</summary>
/// <remarks>
/// A GIF frame may cover only a part of the logical screen and leave pixels undrawn, so what is seen depends on the
/// frames before it and on how they were disposed of. Every page is therefore a copy of the whole canvas after its frame
/// was drawn. The canvas starts out transparent (the background color of the file is ignored, as viewers do).
/// </remarks>
internal static class GifDecoder
{
    private const int BytesPerPixel = 4;

    /// <summary>The interlace passes, in file order: every 8th row from 0, every 8th from 4, every 4th from 2, every 2nd from 1.</summary>
    private static readonly (int First, int Step)[] InterlacePasses = [(0, 8), (4, 8), (2, 4), (1, 2)];

    /// <summary>Reads the structure of a GIF without decoding its image data.</summary>
    public static async ValueTask<DocumentInfo> IdentifyAsync(HeaderReader reader, ImageDecodeLimits limits)
    {
        GifFile file = await GifFile.ReadAsync(reader, limits, keepFrames: false).ConfigureAwait(false);
        return new DocumentInfo(DocumentFormat.Gif, file.Width, file.Height, 72.0, 72.0, file.FrameCount, PixelFormat.Rgba32);
    }

    /// <summary>Decodes the requested frames.</summary>
    /// <exception cref="ImageCodecException">The data is malformed or exceeds a limit.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page range is negative or starts after the last frame.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Document Decode(byte[] data, DecodeOptions options, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        int start = options.StartPage ?? 0;
        if (start < 0 || options.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }

        using var input = new MemoryStream(data, writable: false);
        var reader = HeaderReader.ForSync(input, limits, GifFile.Fmt, cancellationToken);
        GifFile file = HeaderReader.Run(GifFile.ReadAsync(reader, limits, keepFrames: true));
        if (start >= file.FrameCount)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page ({file.FrameCount} pages).");
        }

        int count = Math.Min(options.PageCount ?? int.MaxValue, file.FrameCount - start);
        AnimationMetadata? animation = file.RepeatCount is { } repeatCount ? new AnimationMetadata { RepeatCount = repeatCount } : null;
        List<DocumentPage> pages = count == 0 ? [] : DecodePages(data, file, start, count, limits, cancellationToken);
        return new Document(pages, DocumentFormat.Gif, backingResource: null, animation);
    }

    private static List<DocumentPage> DecodePages(
        byte[] data, GifFile file, int start, int count, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        // Frames lie within the logical screen, so this bounds the buffers of each of them as well.
        int canvasBytes = ImageIO.CheckPixelBuffer(file.Width, file.Height, PixelFormat.Rgba32, limits, GifFile.Fmt);
        if ((long)canvasBytes * count > limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.PixelLimitExceeded(
                $"GIF: {count} frames of {canvasBytes} bytes exceed the {limits.MaxTotalPixelBytes} byte total pixel limit");
        }

        int last = start + count - 1;
        int largestFrame = 0;
        for (int i = 0; i <= last; i++)
        {
            largestFrame = Math.Max(largestFrame, file.Frames[i].Width * file.Frames[i].Height);
        }

        var pages = new List<DocumentPage>(count);
        var compositor = new Compositor(data, file.Width, canvasBytes, largestFrame);
        for (int i = 0; i <= last; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GifFrame frame = file.Frames[i];
            byte[]? pixels = compositor.Draw(frame, keep: i >= start, isLast: i == last, cancellationToken);
            if (pixels is not null)
            {
                var image = new RasterImage(file.Width, file.Height, PixelFormat.Rgba32, pixels);
                pages.Add(DocumentPage.FromRaster(image, PageMetadata(file, frame)));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return pages;
    }

    /// <summary>A still image has no frame metadata: a single frame that is not looped and states neither a delay nor a disposal method.</summary>
    private static AnimationFrameMetadata? PageMetadata(GifFile file, GifFrame frame) =>
        file.FrameCount == 1 && file.RepeatCount is null && frame.Metadata == new AnimationFrameMetadata() ? null : frame.Metadata;

    /// <summary>Draws frames onto the canvas in order, applying their disposal methods.</summary>
    private sealed class Compositor(byte[] data, int canvasWidth, int canvasBytes, int largestFrame)
    {
        private readonly int _stride = canvasWidth * BytesPerPixel;
        private readonly byte[] _canvas = new byte[canvasBytes];
        private readonly byte[] _indices = new byte[largestFrame];
        private readonly uint[] _palette = new uint[256];
        private readonly GifLzw.StringTable _strings = new();

        /// <summary>
        /// Draws <paramref name="frame"/> and disposes of it; returns what the canvas showed in between when
        /// <paramref name="keep"/> is set. The last frame is not disposed of, and the canvas itself returned for it.
        /// </summary>
        public byte[]? Draw(GifFrame frame, bool keep, bool isLast, CancellationToken cancellationToken)
        {
            Span<byte> indices = _indices.AsSpan(0, frame.Width * frame.Height);
            GifLzw.Decode(data, frame.DataOffset, frame.MinimumCodeSize, indices, _strings, cancellationToken);
            if (isLast)
            {
                Composite(frame, indices);
                return _canvas;
            }

            byte[]? before = frame.Metadata.DisposalMethod == FrameDisposalMethod.RestoreToPrevious ? Save(frame) : null;
            Composite(frame, indices);
            byte[]? shown = keep ? (byte[])_canvas.Clone() : null;
            if (before is not null)
            {
                int rowBytes = frame.Width * BytesPerPixel;
                for (int y = 0; y < frame.Height; y++)
                {
                    before.AsSpan(y * rowBytes, rowBytes).CopyTo(Row(frame, y));
                }
            }
            else if (frame.Metadata.DisposalMethod == FrameDisposalMethod.RestoreToBackground)
            {
                for (int y = 0; y < frame.Height; y++)
                {
                    Row(frame, y).Clear();
                }
            }

            return shown;
        }

        /// <summary>The canvas pixels under row <paramref name="y"/> of <paramref name="frame"/>.</summary>
        private Span<byte> Row(GifFrame frame, int y) =>
            _canvas.AsSpan(((frame.Top + y) * _stride) + (frame.Left * BytesPerPixel), frame.Width * BytesPerPixel);

        /// <summary>Copies the canvas pixels under <paramref name="frame"/>.</summary>
        private byte[] Save(GifFrame frame)
        {
            int rowBytes = frame.Width * BytesPerPixel;
            byte[] saved = new byte[rowBytes * frame.Height];
            for (int y = 0; y < frame.Height; y++)
            {
                Row(frame, y).CopyTo(saved.AsSpan(y * rowBytes));
            }

            return saved;
        }

        private void Composite(GifFrame frame, ReadOnlySpan<byte> indices)
        {
            LoadPalette(frame.Colors);
            if (!frame.Interlaced)
            {
                for (int y = 0; y < frame.Height; y++)
                {
                    DrawRow(frame, indices.Slice(y * frame.Width, frame.Width), y);
                }

                return;
            }

            int stored = 0;
            foreach ((int first, int step) in InterlacePasses)
            {
                for (int y = first; y < frame.Height; y += step)
                {
                    DrawRow(frame, indices.Slice(stored * frame.Width, frame.Width), y);
                    stored++;
                }
            }
        }

        private void DrawRow(GifFrame frame, ReadOnlySpan<byte> indices, int y)
        {
            Span<uint> row = MemoryMarshal.Cast<byte, uint>(Row(frame, y));
            int transparent = frame.TransparentIndex;
            int entries = frame.Colors.Entries;
            for (int x = 0; x < indices.Length; x++)
            {
                int index = indices[x];
                if (index == transparent)
                {
                    continue;
                }

                if (index >= entries)
                {
                    throw new ImageCodecException($"GIF: color index {index} is outside the {entries} entry color table");
                }

                row[x] = _palette[index];
            }
        }

        /// <summary>Loads a color table as pixels in memory order (R, G, B, A = 255).</summary>
        private void LoadPalette(GifColorTable table)
        {
            Span<byte> pixels = MemoryMarshal.AsBytes(_palette.AsSpan());
            ReadOnlySpan<byte> colors = data.AsSpan(table.Offset, table.Entries * 3);
            for (int i = 0; i < table.Entries; i++)
            {
                Span<byte> pixel = pixels.Slice(i * BytesPerPixel, BytesPerPixel);
                colors.Slice(i * 3, 3).CopyTo(pixel);
                pixel[3] = 255;
            }
        }
    }
}
