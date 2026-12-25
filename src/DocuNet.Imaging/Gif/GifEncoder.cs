using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Gif;

/// <summary>Writes every page of a document as a frame of one GIF89a file.</summary>
/// <remarks>
/// <para>
/// Each page is written as a whole frame at the top left corner of the logical screen, which is as large as the widest and
/// the highest page. The first frame's palette becomes the global color table; frames with another palette get a local one.
/// </para>
/// <para>
/// The size of the logical screen is only known once every page has been rendered, so the file is assembled in memory
/// and returned whole. Pages that are rendered on demand are rendered one after the other; of those not yet compressed at
/// most two are held at a time, one of them as color indices only. Pages that are in memory anyway are reduced and
/// compressed a few at a time on several cores (see <see cref="FrameReader"/>). The result does not depend on that.
/// </para>
/// </remarks>
internal static class GifEncoder
{
    private const int HeaderSize = 13;

    /// <summary>Encodes <paramref name="document"/> into memory.</summary>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">The pages are larger than a GIF can describe.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static MemoryStream Encode(Document document, double dpi, GifEncoderOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        int pageCount = document.PageCount;
        if (pageCount == 0)
        {
            throw new ArgumentException("GIF: the document has no pages to encode", nameof(document));
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var frames = new FrameReader(document, dpi, options.Dither, cancellationToken);
        (IndexedFrame frame, MemoryStream? compressed) = frames.Read(0);
        byte[] globalPalette = frame.Palette;
        int globalPaletteBits = PaletteBits(globalPalette);

        var output = new MemoryStream();
        output.Write(new byte[HeaderSize]); // filled in at the end
        WritePalette(output, globalPalette, globalPaletteBits);
        if (RepeatCount(document, options) is { } count)
        {
            WriteLoopExtension(output, count);
        }

        int width = frame.Width;
        int height = frame.Height;
        var canvas = new Coverage();
        for (int i = 0; i < pageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (IndexedFrame? next, MemoryStream? nextCompressed) = i + 1 < pageCount ? frames.Read(i + 1) : default;
            if (next is not null)
            {
                width = Math.Max(width, next.Width);
                height = Math.Max(height, next.Height);
                CheckSize(width, height, "the logical screen that holds pages of different sizes");
            }

            AnimationFrameMetadata? metadata = document.Pages[i].FrameMetadata;
            if (pageCount > 1 || metadata is not null || frame.TransparentIndex >= 0)
            {
                TimeSpan delay = metadata?.Delay ?? (pageCount > 1 ? options.DefaultFrameDelay : TimeSpan.Zero);
                FrameDisposalMethod disposal = metadata?.DisposalMethod ?? FrameDisposalMethod.Unspecified;
                if (next is not null)
                {
                    canvas.Grow(width, height);
                    disposal = canvas.Show(frame, disposal, next);
                }

                WriteGraphicControl(output, delay, disposal, frame.TransparentIndex);
            }

            WriteImage(output, frame, usesGlobalPalette: frame.Palette.AsSpan().SequenceEqual(globalPalette), compressed, cancellationToken);
            (frame, compressed) = (next ?? frame, nextCompressed);
        }

        cancellationToken.ThrowIfCancellationRequested();
        output.WriteByte(0x3B); // trailer
        WriteHeader(output.GetBuffer(), width, height, globalPaletteBits);
        return output;
    }

    /// <summary>The repeat count to write, or null to write no looping extension, so that the animation plays once.</summary>
    private static int? RepeatCount(Document document, GifEncoderOptions options)
    {
        if (options.PlayOnce)
        {
            return null;
        }

        // A GIF decoded without a repeat count plays once, and stays that way; other documents never stated anything.
        bool loopsByDefault = document.PageCount > 1 && document.SourceFormat != DocumentFormat.Gif;
        return options.RepeatCount ?? document.Animation?.RepeatCount ?? (loopsByDefault ? 0 : null);
    }

    /// <summary>
    /// Checks that <paramref name="what"/> can be written: a GIF states each dimension in 16 bits, and a decoder (this
    /// one included) needs one buffer of color indices (one byte per pixel) for it.
    /// </summary>
    private static void CheckSize(int width, int height, string what)
    {
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw ImageCodecException.LimitExceeded(
                $"GIF: {what} is {width}x{height} pixels, but a GIF is at most {ushort.MaxValue} pixels wide and {ushort.MaxValue} pixels high");
        }

        long pixels = (long)width * height;
        if (pixels > Array.MaxLength)
        {
            throw ImageCodecException.LimitExceeded(
                $"GIF: {what} is {width}x{height} = {pixels} pixels, more than the {Array.MaxLength} pixels a single buffer can hold");
        }
    }

    private static void WriteHeader(Span<byte> header, int width, int height, int globalPaletteBits)
    {
        "GIF89a"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)height);
        header[10] = (byte)(0xF0 | (globalPaletteBits - 1)); // global color table, 8 bits per channel
        header[11] = 0; // background color index
        header[12] = 0; // no pixel aspect ratio
    }

    private static void WriteLoopExtension(MemoryStream output, int repeatCount)
    {
        output.Write([0x21, 0xFF, 11]);
        output.Write("NETSCAPE2.0"u8);
        Span<byte> loop = [3, 1, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(loop[2..], (ushort)Math.Min(repeatCount, ushort.MaxValue));
        output.Write(loop);
    }

    private static void WriteGraphicControl(MemoryStream output, TimeSpan delay, FrameDisposalMethod disposal, int transparentIndex)
    {
        Span<byte> extension = [0x21, 0xF9, 4, 0, 0, 0, 0, 0];
        extension[3] = (byte)(((int)disposal << 2) | (transparentIndex >= 0 ? 1 : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(extension[4..], ToHundredths(delay));
        extension[6] = (byte)Math.Max(transparentIndex, 0);
        output.Write(extension);
    }

    /// <summary>Rounds to 1/100 s, but never a positive delay to 0, which viewers replace with a delay of their own.</summary>
    private static ushort ToHundredths(TimeSpan delay) => delay == TimeSpan.Zero
        ? (ushort)0
        : (ushort)Math.Clamp(Math.Round(delay.TotalMilliseconds / 10.0, MidpointRounding.AwayFromZero), 1, ushort.MaxValue);

    /// <summary>Writes a frame, compressing it unless its <paramref name="compressed"/> data are there already.</summary>
    private static void WriteImage(
        MemoryStream output, IndexedFrame frame, bool usesGlobalPalette, MemoryStream? compressed, CancellationToken cancellationToken)
    {
        int bits = PaletteBits(frame.Palette);
        Span<byte> descriptor = [0x2C, 0, 0, 0, 0, 0, 0, 0, 0, 0]; // at 0,0; not interlaced
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..], (ushort)frame.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..], (ushort)frame.Height);
        if (usesGlobalPalette)
        {
            output.Write(descriptor);
        }
        else
        {
            descriptor[9] = (byte)(0x80 | (bits - 1));
            output.Write(descriptor);
            WritePalette(output, frame.Palette, bits);
        }

        if (compressed is not null)
        {
            compressed.WriteTo(output);
        }
        else
        {
            Compress(frame, output, cancellationToken);
        }
    }

    private static void Compress(IndexedFrame frame, MemoryStream output, CancellationToken cancellationToken) =>
        GifLzw.Encode(frame.Indices, Math.Max(PaletteBits(frame.Palette), GifLzw.MinCodeSize), output, cancellationToken);

    /// <summary>The smallest n (1..8) for which a color table of 2^n entries holds <paramref name="palette"/>.</summary>
    private static int PaletteBits(byte[] palette)
    {
        int bits = 1;
        while (3 << bits < palette.Length)
        {
            bits++;
        }

        return bits;
    }

    /// <summary>Writes <paramref name="palette"/>, padded with black to 2^<paramref name="bits"/> entries.</summary>
    private static void WritePalette(MemoryStream output, byte[] palette, int bits)
    {
        output.Write(palette);
        output.Write(new byte[(3 << bits) - palette.Length]);
    }

    /// <summary>
    /// Renders the pages in order and reduces them to color indices. Consecutive pages that are in memory are reduced, and
    /// compressed as well, in batches on several cores.
    /// </summary>
    private sealed class FrameReader : IDisposable
    {
        /// <summary>
        /// The most threads used, including the calling ones. Documents encoded at the same time share them, so that many
        /// callers do not flood the thread pool: each one that has only its own thread left does without the pool.
        /// </summary>
        private const int MaxWorkers = 8;

        /// <summary>A batch has at most this many frames per thread: enough to even out frames that take longer than others.</summary>
        private const int FramesPerWorker = 2;

        /// <summary>The most pixels in a batch, which bounds the memory for color indices (one byte per pixel).</summary>
        private const long MaxBatchPixels = 1 << 25;

        /// <summary>A batch with fewer pixels is not worth the threads.</summary>
        private const long MinBatchPixels = 1 << 16;

        /// <summary>The number of documents being encoded now, in the whole process.</summary>
        private static int s_activeDocuments;

        private readonly Document _document;
        private readonly double _dpi;
        private readonly DitherMode _dither;
        private readonly CancellationToken _cancellationToken;
        private readonly Queue<(IndexedFrame Frame, MemoryStream? Compressed)> _ready = new();

        public FrameReader(Document document, double dpi, DitherMode dither, CancellationToken cancellationToken)
        {
            _document = document;
            _dpi = dpi;
            _dither = dither;
            _cancellationToken = cancellationToken;
            Interlocked.Increment(ref s_activeDocuments);
        }

        public void Dispose() => Interlocked.Decrement(ref s_activeDocuments);

        /// <summary>Returns the next page (each must be read once, in order), with its compressed data if they were made already.</summary>
        public (IndexedFrame Frame, MemoryStream? Compressed) Read(int pageIndex)
        {
            if (_ready.Count == 0 && !EncodeBatch(pageIndex))
            {
                RasterImage image = _document.Pages[pageIndex].RenderToRaster(_dpi, _cancellationToken);
                CheckSize(image.Width, image.Height, $"page {pageIndex}");
                return (GifPalettizer.Convert(image, _dither, _cancellationToken), null);
            }

            return _ready.Dequeue();
        }

        /// <summary>
        /// Encodes a batch of pages from <paramref name="start"/> on, or returns false if there is too little to do at once,
        /// or no thread to do it with.
        /// </summary>
        private bool EncodeBatch(int start)
        {
            int workers = Math.Min(Environment.ProcessorCount, MaxWorkers) / Volatile.Read(ref s_activeDocuments);
            if (workers < 2)
            {
                return false;
            }

            List<RasterImage> images = CollectBatch(start, workers * FramesPerWorker, out long pixels);
            if (images.Count < 2 || pixels < MinBatchPixels)
            {
                return false;
            }

            var batch = new (IndexedFrame Frame, MemoryStream? Compressed)[images.Count];
            try
            {
                // The calling thread takes part, so this completes even when the thread pool has no thread to spare.
                Parallel.For(
                    0,
                    batch.Length,
                    new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = _cancellationToken },
                    i =>
                    {
                        IndexedFrame frame = GifPalettizer.Convert(images[i], _dither, _cancellationToken);
                        var compressed = new MemoryStream();
                        Compress(frame, compressed, _cancellationToken);
                        batch[i] = (frame, compressed);
                    });
            }
            catch (AggregateException ex)
            {
                ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]);
            }

            Array.ForEach(batch, _ready.Enqueue);
            return true;
        }

        /// <summary>
        /// The pages from <paramref name="start"/> on, up to the first one that has to be rendered, is too large for a GIF
        /// (which is reported when its turn comes) or would make the batch too large.
        /// </summary>
        private List<RasterImage> CollectBatch(int start, int maxPages, out long pixels)
        {
            var images = new List<RasterImage>();
            pixels = 0;
            int end = (int)Math.Min(_document.PageCount, (long)start + maxPages);
            for (int i = start; i < end && _document.Pages[i].IsRaster; i++)
            {
                RasterImage image = _document.Pages[i].RenderToRaster(_dpi, _cancellationToken);
                long size = (long)image.Width * image.Height;
                if (image.Width > ushort.MaxValue || image.Height > ushort.MaxValue || pixels + size > MaxBatchPixels)
                {
                    break;
                }

                pixels += size;
                images.Add(image);
            }

            return images;
        }
    }

    /// <summary>Tracks which pixels of a viewer's canvas are drawn, to choose disposal methods that keep the pages complete.</summary>
    /// <remarks>
    /// Pages are complete images: where one is transparent (or smaller than the logical screen), nothing of the pages before
    /// it should show. A frame whose disposal method is unspecified is therefore cleared if anything on the canvas would
    /// shine through the next page. A disposal method that the caller did specify is written as it is.
    /// <para>
    /// The canvas can be vastly larger than the pages (a very wide one and a very high one), so pixels are only tracked up
    /// to <see cref="MaxTrackedPixels"/>. Beyond, the size of the area drawn in decides, as if all of it were opaque: that
    /// may clear a frame without need, but never lets one shine through.
    /// </para>
    /// </remarks>
    private sealed class Coverage
    {
        private const int MaxTrackedPixels = 1 << 24;

        private int _width;
        private int _height;

        /// <summary>One entry per canvas pixel, or null once the canvas is too large to track.</summary>
        private bool[]? _drawn = [];

        // All drawn pixels are within this area at the top left corner.
        private int _drawnWidth;
        private int _drawnHeight;

        /// <summary>Enlarges the canvas to the given size.</summary>
        public void Grow(int width, int height)
        {
            if (_drawn is null || (width == _width && height == _height))
            {
                return;
            }

            long pixels = (long)width * height;
            if (pixels > MaxTrackedPixels)
            {
                _drawn = null;
                return;
            }

            bool[] drawn = new bool[pixels];
            for (int y = 0; y < _height; y++)
            {
                _drawn.AsSpan(y * _width, _width).CopyTo(drawn.AsSpan(y * width));
            }

            (_width, _height, _drawn) = (width, height, drawn);
        }

        /// <summary>Draws and disposes of <paramref name="frame"/>; returns the disposal method to write for it.</summary>
        public FrameDisposalMethod Show(IndexedFrame frame, FrameDisposalMethod disposal, IndexedFrame next)
        {
            if (disposal is FrameDisposalMethod.Unspecified or FrameDisposalMethod.None)
            {
                Draw(frame);
            }

            if (disposal == FrameDisposalMethod.Unspecified && ShinesThrough(next))
            {
                disposal = FrameDisposalMethod.RestoreToBackground;
            }

            if (disposal == FrameDisposalMethod.RestoreToBackground)
            {
                Clear(frame);
            }

            return disposal;
        }

        private void Clear(IndexedFrame frame)
        {
            if (frame.Width >= _drawnWidth && frame.Height >= _drawnHeight)
            {
                (_drawnWidth, _drawnHeight) = (0, 0);
            }

            for (int y = 0; _drawn is not null && y < frame.Height; y++)
            {
                _drawn.AsSpan(y * _width, frame.Width).Clear();
            }
        }

        private void Draw(IndexedFrame frame)
        {
            _drawnWidth = Math.Max(_drawnWidth, frame.Width);
            _drawnHeight = Math.Max(_drawnHeight, frame.Height);
            if (_drawn is null)
            {
                return;
            }

            for (int y = 0; y < frame.Height; y++)
            {
                ReadOnlySpan<byte> indices = frame.Indices.AsSpan(y * frame.Width, frame.Width);
                Span<bool> drawn = _drawn.AsSpan(y * _width, frame.Width);
                for (int x = 0; x < indices.Length; x++)
                {
                    drawn[x] |= indices[x] != frame.TransparentIndex;
                }
            }
        }

        /// <summary>
        /// True when a drawn pixel is not covered by an opaque pixel of <paramref name="next"/> or, when pixels are not
        /// tracked, may not be.
        /// </summary>
        private bool ShinesThrough(IndexedFrame next)
        {
            if (_drawn is null)
            {
                return next.TransparentIndex >= 0 || next.Width < _drawnWidth || next.Height < _drawnHeight;
            }

            if (_drawn.AsSpan(next.Height * _width).Contains(true))
            {
                return true;
            }

            for (int y = 0; y < next.Height; y++)
            {
                ReadOnlySpan<bool> drawn = _drawn.AsSpan(y * _width, _width);
                if (drawn[next.Width..].Contains(true))
                {
                    return true;
                }

                ReadOnlySpan<byte> indices = next.Indices.AsSpan(y * next.Width, next.Width);
                for (int x = 0; x < indices.Length; x++)
                {
                    if (drawn[x] && indices[x] == next.TransparentIndex)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
