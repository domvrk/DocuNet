using System.Buffers.Binary;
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
        bool writeIcc = ImageIO.ShouldWriteIccProfile(image, grayChannels: false);
        if (!writeIcc && !image.HasExifProfile && !image.HasXmpProfile)
        {
            WriteRiff(output, [(WebpContainer.Vp8L, bitstream)]);
            return;
        }

        var chunks = new List<(uint, byte[])> { (WebpContainer.Vp8X, Vp8XPayload(image, writeIcc, hasAlpha, animated: false, image.Width, image.Height)) };
        if (writeIcc)
        {
            chunks.Add((WebpContainer.Iccp, image.IccProfile.ToArray()));
        }

        chunks.Add((WebpContainer.Vp8L, bitstream));
        AddMetadata(chunks, image);
        WriteRiff(output, chunks);
    }

    private static void EncodeAnimation(Document document, double renderDpi, Stream output, CancellationToken cancellationToken)
    {
        var frames = new List<(RasterImage Image, AnimationFrameMetadata? Metadata)>(document.PageCount);
        int canvasWidth = 0;
        int canvasHeight = 0;
        foreach (DocumentPage page in document.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RasterImage image = page.RenderToRaster(renderDpi, cancellationToken);
            frames.Add((image, page.FrameMetadata));
            canvasWidth = Math.Max(canvasWidth, image.Width);
            canvasHeight = Math.Max(canvasHeight, image.Height);
        }

        RasterImage first = frames[0].Image;
        bool writeIcc = ImageIO.ShouldWriteIccProfile(first, grayChannels: false);
        var chunks = new List<(uint, byte[])> { (WebpContainer.Vp8X, []) };
        if (writeIcc)
        {
            chunks.Add((WebpContainer.Iccp, first.IccProfile.ToArray()));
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

        bool anyAlpha = false;
        foreach ((RasterImage page, AnimationFrameMetadata? metadata) in frames)
        {
            // Frames replace the whole canvas: a smaller page is padded with transparency, so nothing of an earlier,
            // larger frame shows through around it.
            RasterImage image = PadToCanvas(page, canvasWidth, canvasHeight);
            byte[] bitstream = EncodeBitstream(image, out bool frameAlpha, cancellationToken);
            anyAlpha |= frameAlpha;
            byte[] frame = new byte[16 + 8 + bitstream.Length + (bitstream.Length & 1)];
            WriteUInt24(frame.AsSpan(6), image.Width - 1);
            WriteUInt24(frame.AsSpan(9), image.Height - 1);
            WriteUInt24(frame.AsSpan(12), (int)Math.Clamp((metadata?.Delay ?? TimeSpan.Zero).TotalMilliseconds, 0, 0xFFFFFF));
            // Frames replace what is under them (no blending); restoring to the background clears their rectangle.
            frame[15] = (byte)(0x02 | (metadata?.DisposalMethod == FrameDisposalMethod.RestoreToBackground ? 0x01 : 0x00));
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16), WebpContainer.Vp8L);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(20), (uint)bitstream.Length);
            bitstream.CopyTo(frame, 24);
            chunks.Add((WebpContainer.Anmf, frame));
        }

        chunks[0] = (WebpContainer.Vp8X, Vp8XPayload(first, writeIcc, anyAlpha, animated: true, canvasWidth, canvasHeight));
        AddMetadata(chunks, first);
        WriteRiff(output, chunks);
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

    private static void AddMetadata(List<(uint, byte[])> chunks, RasterImage image)
    {
        if (image.HasExifProfile)
        {
            chunks.Add((WebpContainer.Exif, image.ExifProfile.ToArray()));
        }

        if (image.HasXmpProfile)
        {
            chunks.Add((WebpContainer.Xmp, image.XmpProfile.ToArray()));
        }
    }

    /// <summary>Encodes a page as a <c>VP8L</c> bitstream: alpha is kept when the page's format has it and uses it.</summary>
    private static byte[] EncodeBitstream(RasterImage image, out bool hasAlpha, CancellationToken cancellationToken)
    {
        if (image.Width > 16384 || image.Height > 16384)
        {
            throw new ImageCodecException($"WebP: a {image.Width}x{image.Height} image is larger than the 16384 x 16384 pixels VP8L allows");
        }

        bool alphaFormat = image.Format is PixelFormat.Rgba32 or PixelFormat.Bgra32 or PixelFormat.GrayAlpha16 or PixelFormat.Rgba64;
        RasterImage rgba = image.Format == PixelFormat.Rgba32 ? image : image.ConvertTo(PixelFormat.Rgba32);
        ReadOnlySpan<byte> data = rgba.ReadOnlyData;
        uint[] argb = new uint[image.Width * image.Height];
        hasAlpha = false;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<byte> row = data.Slice(y * rgba.Stride, image.Width * 4);
            int target = y * image.Width;
            for (int x = 0; x < image.Width; x++)
            {
                byte a = alphaFormat ? row[(x * 4) + 3] : (byte)255;
                hasAlpha |= a != 255;
                argb[target + x] = ((uint)a << 24) | ((uint)row[x * 4] << 16) | ((uint)row[(x * 4) + 1] << 8) | row[(x * 4) + 2];
            }
        }

        return Vp8LEncoder.Encode(argb, image.Width, image.Height, hasAlpha, cancellationToken);
    }

    private static byte[] Vp8XPayload(RasterImage image, bool icc, bool hasAlpha, bool animated, int width, int height)
    {
        byte[] payload = new byte[10];
        int flags = (icc ? WebpContainer.FlagIcc : 0)
            | (hasAlpha ? WebpContainer.FlagAlpha : 0)
            | (image.HasExifProfile ? WebpContainer.FlagExif : 0)
            | (image.HasXmpProfile ? WebpContainer.FlagXmp : 0)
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
