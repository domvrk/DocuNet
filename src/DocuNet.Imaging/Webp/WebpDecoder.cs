using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Internal;

namespace DocuNet.Imaging.Webp;

/// <summary>Decodes a WebP file held in memory: a still image, or the frames of an animation composited onto its canvas.</summary>
internal static class WebpDecoder
{
    /// <summary>Decodes the requested pages.</summary>
    /// <exception cref="ImageCodecException">The data is malformed or exceeds a limit.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The page range is negative or starts after the last page.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Document Decode(byte[] data, DecodeOptions options, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        WebpFile file = WebpContainer.Parse(data, limits);
        if (!file.Animated)
        {
            if (!ImageIO.IsSinglePageRequested(options))
            {
                return new Document([], DocumentFormat.WebP);
            }

            RasterImage image = DecodeStill(data, file, limits, cancellationToken);
            return Document.FromRaster(AttachMetadata(image, file), DocumentFormat.WebP);
        }

        int start = options.StartPage ?? 0;
        if (start < 0 || options.PageCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartPage and PageCount must not be negative.");
        }

        if (start >= file.Frames.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"StartPage {start} is beyond the last page ({file.Frames.Count} pages).");
        }

        int count = Math.Min(options.PageCount ?? int.MaxValue, file.Frames.Count - start);
        // A loop count of 1 plays once: like a GIF without a looping extension, that has no animation metadata.
        AnimationMetadata? animation = file.LoopCount == 1 ? null : new AnimationMetadata { RepeatCount = Math.Max(file.LoopCount - 1, 0) };
        List<DocumentPage> pages = count == 0 ? [] : DecodeFrames(data, file, start, count, limits, cancellationToken);
        return new Document(pages, DocumentFormat.WebP, backingResource: null, animation);
    }

    private static RasterImage DecodeStill(byte[] data, WebpFile file, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        PixelFormat format = file.HasAlpha ? PixelFormat.Rgba32 : PixelFormat.Rgb24;
        int bytes = CheckStillBuffer(file, format, limits);
        WebpImageData image = file.Image!;
        if (image.Lossless && !file.HasAlpha)
        {
            // The VP8L alpha_is_used bit is only a hint (RFC 9649 §3.4): keep alpha the decoded pixels actually use.
            uint[] argb = Vp8LDecoder.Decode(data, image.Offset, image.Length, limits, cancellationToken, out _, out _);
            bool rgba = UsesAlpha(argb);
            if (rgba)
            {
                format = PixelFormat.Rgba32;
                bytes = CheckStillBuffer(file, format, limits);
            }

            byte[] converted = new byte[bytes];
            ArgbToBytes(argb, rgba, converted);
            return new RasterImage(file.CanvasWidth, file.CanvasHeight, format, converted);
        }

        byte[] pixels = new byte[bytes];
        DecodeImage(data, image, file.HasAlpha, pixels, limits, cancellationToken);
        return new RasterImage(file.CanvasWidth, file.CanvasHeight, format, pixels);
    }

    private static int CheckStillBuffer(WebpFile file, PixelFormat format, ImageDecodeLimits limits)
    {
        int bytes = ImageIO.CheckPixelBuffer(file.CanvasWidth, file.CanvasHeight, format, limits, WebpContainer.Fmt);
        if (bytes > limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.PixelLimitExceeded($"WebP: the image of {bytes} bytes exceeds the {limits.MaxTotalPixelBytes} byte total pixel limit");
        }

        return bytes;
    }

    private static bool UsesAlpha(uint[] argb)
    {
        foreach (uint pixel in argb)
        {
            if (pixel < 0xFF000000u)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Converts ARGB pixels to RGBA (4 bytes a pixel) when <paramref name="rgba"/>, else RGB (3 bytes a pixel).</summary>
    private static void ArgbToBytes(uint[] argb, bool rgba, byte[] output)
    {
        int bpp = rgba ? 4 : 3;
        for (int i = 0, o = 0; i < argb.Length; i++, o += bpp)
        {
            uint pixel = argb[i];
            output[o] = (byte)(pixel >> 16);
            output[o + 1] = (byte)(pixel >> 8);
            output[o + 2] = (byte)pixel;
            if (rgba)
            {
                output[o + 3] = (byte)(pixel >> 24);
            }
        }
    }

    /// <summary>
    /// Decodes an image bitstream into <paramref name="output"/>: RGBA (4 bytes a pixel) when <paramref name="rgba"/>,
    /// else RGB (3 bytes a pixel).
    /// </summary>
    private static void DecodeImage(byte[] data, WebpImageData image, bool rgba, byte[] output, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        if (image.Lossless)
        {
            uint[] argb = Vp8LDecoder.Decode(data, image.Offset, image.Length, limits, cancellationToken, out _, out _);
            ArgbToBytes(argb, rgba, output);
            return;
        }

        Vp8Frame frame = Vp8Decoder.Decode(data, image.Offset, image.Length, limits, cancellationToken);
        byte[]? alpha = null;
        if (rgba)
        {
            alpha = image.AlphaOffset >= 0
                ? WebpAlpha.Decode(data, image.AlphaOffset, image.AlphaLength, frame.Width, frame.Height, limits, cancellationToken)
                : null;
            if (alpha is null)
            {
                alpha = new byte[frame.Width * frame.Height];
                alpha.AsSpan().Fill(255);
            }
        }

        frame.ToPixels(alpha, output);
    }

    /// <summary>Attaches the ICC profile, EXIF and XMP of the file to a freshly decoded image.</summary>
    private static RasterImage AttachMetadata(RasterImage image, WebpFile file) =>
        ImageIO.AttachIccProfile(image, file.Icc, sourceGray: false).WithMetadataSharingBuffer(file.Exif, file.Xmp);

    private static List<DocumentPage> DecodeFrames(byte[] data, WebpFile file, int start, int count, ImageDecodeLimits limits, CancellationToken cancellationToken)
    {
        int width = file.CanvasWidth;
        int height = file.CanvasHeight;
        int canvasBytes = ImageIO.CheckPixelBuffer(width, height, PixelFormat.Rgba32, limits, WebpContainer.Fmt);
        if ((long)canvasBytes * count > limits.MaxTotalPixelBytes)
        {
            throw ImageCodecException.PixelLimitExceeded(
                $"WebP: {count} frames of {canvasBytes} bytes exceed the {limits.MaxTotalPixelBytes} byte total pixel limit");
        }

        byte[] canvas = new byte[canvasBytes];
        var pages = new List<DocumentPage>(count);
        WebpFrame? previous = null;
        int last = start + count - 1;
        for (int i = 0; i <= last; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WebpFrame frame = file.Frames[i];
            if (previous is { DisposeToBackground: true })
            {
                ClearRectangle(canvas, width, height, previous);
            }

            int frameBytes = ImageIO.CheckPixelBuffer(frame.Width, frame.Height, PixelFormat.Rgba32, limits, WebpContainer.Fmt);
            byte[] pixels = new byte[frameBytes];
            DecodeImage(data, frame.Image, rgba: true, pixels, limits, cancellationToken);
            Draw(canvas, width, height, frame, pixels);
            previous = frame;
            if (i >= start)
            {
                var metadata = new AnimationFrameMetadata
                {
                    Delay = TimeSpan.FromMilliseconds(frame.Duration),
                    DisposalMethod = frame.DisposeToBackground ? FrameDisposalMethod.RestoreToBackground : FrameDisposalMethod.None,
                };
                var image = new RasterImage(width, height, PixelFormat.Rgba32, i == last ? canvas : (byte[])canvas.Clone());
                pages.Add(DocumentPage.FromRaster(AttachMetadata(image, file), metadata));
            }
        }

        return pages;
    }

    /// <summary>Clears the part of a frame's rectangle that lies on the canvas to transparent black.</summary>
    private static void ClearRectangle(byte[] canvas, int width, int height, WebpFrame frame)
    {
        int right = Math.Min(width, frame.X + frame.Width);
        int bottom = Math.Min(height, frame.Y + frame.Height);
        for (int y = frame.Y; y < bottom; y++)
        {
            if (right > frame.X)
            {
                canvas.AsSpan(((y * width) + frame.X) * 4, (right - frame.X) * 4).Clear();
            }
        }
    }

    /// <summary>Draws a frame onto the canvas, alpha-blended (as libwebp's non-premultiplied blending) or replacing, clipped to the canvas.</summary>
    private static void Draw(byte[] canvas, int width, int height, WebpFrame frame, byte[] pixels)
    {
        int right = Math.Min(width, frame.X + frame.Width);
        int bottom = Math.Min(height, frame.Y + frame.Height);
        for (int y = frame.Y; y < bottom; y++)
        {
            int source = (y - frame.Y) * frame.Width * 4;
            int target = ((y * width) + frame.X) * 4;
            for (int x = frame.X; x < right; x++, source += 4, target += 4)
            {
                if (!frame.Blend || pixels[source + 3] == 255)
                {
                    pixels.AsSpan(source, 4).CopyTo(canvas.AsSpan(target, 4));
                    continue;
                }

                int srcA = pixels[source + 3];
                if (srcA == 0)
                {
                    continue;
                }

                int dstA = canvas[target + 3];
                if (dstA == 0)
                {
                    // Over a transparent pixel the result is the source itself: no rounding through the division below.
                    pixels.AsSpan(source, 4).CopyTo(canvas.AsSpan(target, 4));
                    continue;
                }

                int dstFactorA = (dstA * (256 - srcA)) >> 8;
                int blendA = srcA + dstFactorA;
                uint scale = (1u << 24) / (uint)blendA;
                for (int c = 0; c < 3; c++)
                {
                    uint blend = (uint)((pixels[source + c] * srcA) + (canvas[target + c] * dstFactorA));
                    canvas[target + c] = (byte)((blend * scale) >> 24);
                }

                canvas[target + 3] = (byte)blendA;
            }
        }
    }
}
