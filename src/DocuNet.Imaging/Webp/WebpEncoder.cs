using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>
/// Writes lossless WebP files: a simple <c>VP8L</c> file for a single image without metadata, otherwise the extended
/// format (<c>VP8X</c>, then <c>ICCP</c>, <c>ANIM</c>, the image or <c>ANMF</c> frames, <c>EXIF</c> and <c>XMP </c>, in
/// the order RFC 9649 prescribes).
/// </summary>
internal static class WebpEncoder
{
    /// <summary>The largest width and height a <c>VP8L</c> bitstream can describe.</summary>
    private const int MaxDimension = 16384;

    /// <summary>The most pixels of an animation encoded at once on several cores, which bounds the memory that takes.</summary>
    private const int MaxPixelsAtOnce = 1 << 24;

    /// <summary>Frames that have fewer pixels in all are not worth more than one thread.</summary>
    private const int MinParallelPixels = 1 << 16;

    /// <summary>How long a page without <see cref="DocumentPage.FrameMetadata"/> is shown in an animation (as in a GIF).</summary>
    private static readonly TimeSpan DefaultFrameDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Encodes a document: a single page as a still image, several pages as an animation.</summary>
    /// <exception cref="ArgumentException">The document has no pages.</exception>
    /// <exception cref="ImageCodecException">A page is larger than the 16384 x 16384 pixels VP8L can describe.</exception>
    public static void Encode(Document document, double renderDpi, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.PageCount == 0)
        {
            throw new ArgumentException("WebP: the document has no pages to encode", nameof(document));
        }

        if (document.PageCount == 1)
        {
            EncodeStill(document.Pages[0].RenderToRaster(renderDpi, cancellationToken), output, cancellationToken);
            return;
        }

        EncodeAnimation(document, renderDpi, output, cancellationToken);
    }

    private static void EncodeStill(RasterImage image, Stream output, CancellationToken cancellationToken)
    {
        byte[] bitstream = EncodeBitstream(image, out bool hasAlpha, cancellationToken);
        Metadata metadata = Metadata.Of(image);
        if (metadata == default)
        {
            WriteRiff(output, [(WebpContainer.Vp8L, bitstream)]);
            return;
        }

        var chunks = new List<(uint, byte[])> { (WebpContainer.Vp8X, Vp8XPayload(metadata, hasAlpha, animated: false, image.Width, image.Height)) };
        if (metadata.Icc is { } icc)
        {
            chunks.Add((WebpContainer.Iccp, icc));
        }

        chunks.Add((WebpContainer.Vp8L, bitstream));
        AddMetadata(chunks, metadata);
        WriteRiff(output, chunks);
    }

    /// <summary>
    /// Encodes the pages as animation frames. Lazy pages are rendered and encoded one after the other, holding one raster at
    /// a time; pages that are in memory anyway are encoded on several cores. Only compressed frames are kept.
    /// </summary>
    /// <remarks>
    /// Every frame covers the canvas, which is as large as the largest page, and the size of a lazy page is only certain
    /// once it is rendered. Frames are therefore encoded for the canvas known so far; those written before a larger page
    /// came up are rendered and encoded again at the end (none in the usual case of equally large pages). A lazy page should
    /// therefore render the same each time. One that does not is written as its last rendering: the file's metadata is read
    /// again with the pixels of page 0, so both always come from the same raster.
    /// </remarks>
    private static void EncodeAnimation(Document document, double renderDpi, Stream output, CancellationToken cancellationToken)
    {
        // Pages in memory are measured up front, so a canvas that cannot be encoded is rejected before any work is done.
        var canvas = new Canvas();
        foreach (DocumentPage page in document.Pages)
        {
            if (page.IsRaster)
            {
                canvas.Include(page.RenderToRaster(renderDpi, cancellationToken));
            }
        }

        var frames = new Frame[document.PageCount];
        Metadata metadata = default;
        var inMemory = new List<int>();
        for (int i = 0; i < frames.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.Pages[i].IsRaster)
            {
                inMemory.Add(i);
            }
            else
            {
                frames[i] = RenderFrame(document.Pages[i], renderDpi, canvas, readMetadata: i == 0, ref metadata, cancellationToken);
            }
        }

        if (document.Pages[0].IsRaster)
        {
            metadata = Metadata.Of(document.Pages[0].RenderToRaster(renderDpi, cancellationToken));
        }

        EncodeInMemory(document, inMemory, renderDpi, canvas.Width, canvas.Height, frames, cancellationToken);
        for (int i = 0; i < frames.Length; i++)
        {
            // The canvas is final now, unless a page renders differently each time.
            if (frames[i].Width != canvas.Width || frames[i].Height != canvas.Height)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (int width, int height) = (canvas.Width, canvas.Height);
                frames[i] = RenderFrame(document.Pages[i], renderDpi, canvas, readMetadata: i == 0, ref metadata, cancellationToken);
                if (canvas.Width != width || canvas.Height != height)
                {
                    throw new ImageCodecException($"WebP: page {i} did not render at the same size twice");
                }
            }
        }

        var chunks = new List<(uint, byte[])>
        {
            (WebpContainer.Vp8X, Vp8XPayload(metadata, Array.Exists(frames, f => f.HasAlpha), animated: true, canvas.Width, canvas.Height)),
        };
        if (metadata.Icc is { } icc)
        {
            chunks.Add((WebpContainer.Iccp, icc));
        }

        // A decoded WebP or GIF that played once (no animation metadata) plays once again; anything else loops.
        int loopCount = document.SourceFormat is DocumentFormat.WebP or DocumentFormat.Gif ? 1 : 0;
        if (document.Animation is { } animation)
        {
            loopCount = animation.RepeatCount == 0 ? 0 : (int)Math.Min(animation.RepeatCount + 1L, ushort.MaxValue);
        }

        byte[] anim = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(anim.AsSpan(4), (ushort)loopCount); // background: transparent black
        chunks.Add((WebpContainer.Anim, anim));
        foreach (Frame frame in frames)
        {
            chunks.Add((WebpContainer.Anmf, frame.Payload));
        }

        AddMetadata(chunks, metadata);
        WriteRiff(output, chunks);
    }

    /// <summary>Encodes the pages that are in memory, for a canvas that holds them all, on the cores that are free.</summary>
    private static void EncodeInMemory(
        Document document, List<int> pages, double renderDpi, int canvasWidth, int canvasHeight, Frame[] frames, CancellationToken cancellationToken)
    {
        long pixels = (long)canvasWidth * canvasHeight;
        int workers = pixels * pages.Count < MinParallelPixels ? 1 : (int)(MaxPixelsAtOnce / pixels);
        SharedCores.ForEach(pages.Count, workers, i =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            DocumentPage page = document.Pages[pages[i]];
            RasterImage raster = page.RenderToRaster(renderDpi, cancellationToken);
            frames[pages[i]] = EncodeFrame(raster, page.FrameMetadata, canvasWidth, canvasHeight, cancellationToken);
        });
    }

    /// <summary>
    /// Renders a page, grows <paramref name="canvas"/> to its size and encodes it for the canvas. Kept out of line so that
    /// nothing refers to the page's raster once it is encoded.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Frame RenderFrame(
        DocumentPage page, double renderDpi, Canvas canvas, bool readMetadata, ref Metadata metadata, CancellationToken cancellationToken)
    {
        RasterImage raster = page.RenderToRaster(renderDpi, cancellationToken);
        canvas.Include(raster);
        if (readMetadata)
        {
            metadata = Metadata.Of(raster);
        }

        return EncodeFrame(raster, page.FrameMetadata, canvas.Width, canvas.Height, cancellationToken);
    }

    /// <summary>Encodes a page as an <c>ANMF</c> payload covering the canvas.</summary>
    private static Frame EncodeFrame(
        RasterImage raster, AnimationFrameMetadata? timing, int canvasWidth, int canvasHeight, CancellationToken cancellationToken)
    {
        // Frames replace the whole canvas: a smaller page is padded with transparency, so nothing of an earlier,
        // larger frame shows through around it.
        RasterImage image = PadToCanvas(raster, canvasWidth, canvasHeight);
        byte[] bitstream = EncodeBitstream(image, out bool hasAlpha, cancellationToken);
        byte[] payload = new byte[16 + 8 + bitstream.Length + (bitstream.Length & 1)];
        WriteUInt24(payload.AsSpan(6), image.Width - 1);
        WriteUInt24(payload.AsSpan(9), image.Height - 1);
        WriteUInt24(payload.AsSpan(12), (int)Math.Clamp((timing?.Delay ?? DefaultFrameDelay).TotalMilliseconds, 0, 0xFFFFFF));

        // Frames replace what is under them (no blending); restoring to the background clears their rectangle.
        payload[15] = (byte)(0x02 | (timing?.DisposalMethod == FrameDisposalMethod.RestoreToBackground ? 0x01 : 0x00));
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16), WebpContainer.Vp8L);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20), (uint)bitstream.Length);
        bitstream.CopyTo(payload, 24);
        return new Frame(payload, image.Width, image.Height, hasAlpha);
    }

    /// <summary>An encoded frame: its <c>ANMF</c> payload, the canvas size it was encoded for and whether it uses alpha.</summary>
    private readonly record struct Frame(byte[] Payload, int Width, int Height, bool HasAlpha);

    /// <summary>The metadata a file carries, copied from an image so that its pixels need not be kept; null when absent.</summary>
    private readonly record struct Metadata(byte[]? Icc, byte[]? Exif, byte[]? Xmp)
    {
        public static Metadata Of(RasterImage image) => new(
            ImageIO.ShouldWriteIccProfile(image, grayChannels: false) ? image.IccProfile.ToArray() : null,
            image.HasExifProfile ? image.ExifProfile.ToArray() : null,
            image.HasXmpProfile ? image.XmpProfile.ToArray() : null);
    }

    /// <summary>The animation canvas: as large as the largest page seen so far.</summary>
    private sealed class Canvas
    {
        public int Width { get; private set; }

        public int Height { get; private set; }

        /// <summary>Grows the canvas to hold <paramref name="page"/>.</summary>
        /// <exception cref="ImageCodecException">The canvas is larger than <c>VP8L</c> allows.</exception>
        public void Include(RasterImage page)
        {
            Width = Math.Max(Width, page.Width);
            Height = Math.Max(Height, page.Height);
            CheckDimensions(Width, Height);
        }
    }

    private static void CheckDimensions(int width, int height)
    {
        if (width > MaxDimension || height > MaxDimension)
        {
            throw new ImageCodecException($"WebP: a {width}x{height} image is larger than the 16384 x 16384 pixels VP8L allows");
        }
    }

    /// <summary>The page on a transparent canvas of the given size (top-left aligned), or the page itself when it fills it.</summary>
    private static RasterImage PadToCanvas(RasterImage page, int canvasWidth, int canvasHeight)
    {
        if (page.Width == canvasWidth && page.Height == canvasHeight)
        {
            return page;
        }

        RasterImage rgba = page.Format == PixelFormat.Rgba32 ? page : page.ConvertTo(PixelFormat.Rgba32);
        byte[] pixels = new byte[canvasWidth * 4L * canvasHeight];
        ReadOnlySpan<byte> source = rgba.ReadOnlyData;
        int rowBytes = page.Width * 4;
        for (int y = 0; y < page.Height; y++)
        {
            source.Slice(y * rgba.Stride, rowBytes).CopyTo(pixels.AsSpan(y * canvasWidth * 4, rowBytes));
        }

        return new RasterImage(canvasWidth, canvasHeight, PixelFormat.Rgba32, pixels);
    }

    private static void AddMetadata(List<(uint, byte[])> chunks, Metadata metadata)
    {
        if (metadata.Exif is { } exif)
        {
            chunks.Add((WebpContainer.Exif, exif));
        }

        if (metadata.Xmp is { } xmp)
        {
            chunks.Add((WebpContainer.Xmp, xmp));
        }
    }

    /// <summary>Encodes a page as a <c>VP8L</c> bitstream: alpha is kept when the page's format has it and uses it.</summary>
    private static byte[] EncodeBitstream(RasterImage image, out bool hasAlpha, CancellationToken cancellationToken)
    {
        CheckDimensions(image.Width, image.Height);
        bool alphaFormat = image.Format is PixelFormat.Rgba32 or PixelFormat.Bgra32 or PixelFormat.GrayAlpha16 or PixelFormat.Rgba64;
        RasterImage rgba = image.Format == PixelFormat.Rgba32 ? image : image.ConvertTo(PixelFormat.Rgba32);
        ReadOnlySpan<byte> data = rgba.ReadOnlyData;
        uint[] argb = new uint[image.Width * image.Height];
        uint opaque = alphaFormat ? 0 : 0xFF000000;
        uint alphas = 0xFF000000;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<uint> row = MemoryMarshal.Cast<byte, uint>(data.Slice(y * rgba.Stride, image.Width * 4));
            Span<uint> target = argb.AsSpan(y * image.Width, row.Length);
            for (int x = 0; x < row.Length; x++)
            {
                uint abgr = BitConverter.IsLittleEndian ? row[x] : BinaryPrimitives.ReverseEndianness(row[x]);
                uint pixel = (abgr & 0xFF00FF00) | ((abgr & 0xFF) << 16) | ((abgr >> 16) & 0xFF) | opaque;
                alphas &= pixel;
                target[x] = pixel;
            }
        }

        hasAlpha = alphas != 0xFF000000;
        return Vp8LEncoder.Encode(argb, image.Width, image.Height, hasAlpha, cancellationToken);
    }

    private static byte[] Vp8XPayload(Metadata metadata, bool hasAlpha, bool animated, int width, int height)
    {
        byte[] payload = new byte[10];
        int flags = (metadata.Icc is not null ? WebpContainer.FlagIcc : 0)
            | (hasAlpha ? WebpContainer.FlagAlpha : 0)
            | (metadata.Exif is not null ? WebpContainer.FlagExif : 0)
            | (metadata.Xmp is not null ? WebpContainer.FlagXmp : 0)
            | (animated ? WebpContainer.FlagAnimation : 0);
        payload[0] = (byte)flags;
        WriteUInt24(payload.AsSpan(4), width - 1);
        WriteUInt24(payload.AsSpan(7), height - 1);
        return payload;
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }

    private static void WriteRiff(Stream output, List<(uint Type, byte[] Payload)> chunks)
    {
        long size = 4;
        foreach ((_, byte[] payload) in chunks)
        {
            size += 8 + payload.Length + (payload.Length & 1);
        }

        if (size > uint.MaxValue - 1)
        {
            throw new ImageCodecException("WebP: the encoded image exceeds the 4 GiB a RIFF file can hold");
        }

        if (output is MemoryStream buffer && output.Position + size + 8 <= Array.MaxLength)
        {
            // Growing by doubling would take up to three times the memory of the file for a moment.
            buffer.Capacity = Math.Max(buffer.Capacity, (int)(output.Position + size + 8));
        }

        Span<byte> header = stackalloc byte[12];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)size);
        "WEBP"u8.CopyTo(header[8..]);
        output.Write(header);
        foreach ((uint type, byte[] payload) in chunks)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header, type);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)payload.Length);
            output.Write(header[..8]);
            output.Write(payload);
            if ((payload.Length & 1) != 0)
            {
                output.WriteByte(0);
            }
        }
    }
}
