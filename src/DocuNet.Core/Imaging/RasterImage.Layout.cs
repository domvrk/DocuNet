namespace DocuNet.Core.Imaging;

/// <content>
/// Layout transforms: <see cref="Resize(ResizeOptions)"/> with fit, fill, crop and pad modes, and canvas padding
/// (<see cref="Pad"/>, <see cref="PadBorders(int, int, int, int, RgbaColor?)"/>).
/// </content>
public sealed partial class RasterImage
{
    /// <summary>
    /// Returns this image resized into the box described by <paramref name="options"/>, according to its
    /// <see cref="ResizeOptions.Mode"/>: stretched, fitted inside (<see cref="ResizeMode.Max"/>), covering
    /// (<see cref="ResizeMode.Min"/>), filled and cropped (<see cref="ResizeMode.Crop"/>), letterboxed
    /// (<see cref="ResizeMode.Pad"/>) or placed unscaled (<see cref="ResizeMode.BoxPad"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Scaling keeps the aspect ratio in every mode but <see cref="ResizeMode.Stretch"/>; the side that limits the scale
    /// becomes exactly its box size and the other is rounded (halves away from zero, at least 1 pixel). The pixels are
    /// resampled as in <see cref="Resize(int, int, ResizeFilter)"/> with <see cref="ResizeOptions.Filter"/>; when the
    /// computed size equals the current one, no resampling happens. Cropping and padding use
    /// <see cref="ResizeOptions.Anchor"/> (see <see cref="AnchorPosition"/>) and padding uses
    /// <see cref="ResizeOptions.PadColor"/>. See <see cref="ResizeOptions"/> and <see cref="ResizeMode"/> for the
    /// meaning of a 0 side and of <see cref="ResizeOptions.AllowUpscale"/> in each mode.
    /// </para>
    /// <para>
    /// The result always has a newly allocated buffer and keeps <see cref="Format"/>, <see cref="DpiX"/>,
    /// <see cref="DpiY"/> and the ICC, EXIF and XMP profiles; for <see cref="PixelFormat.Mono1"/> the padding bits at the
    /// end of each row are zero.
    /// </para>
    /// </remarks>
    /// <param name="options">The target box and resize settings.</param>
    /// <returns>The resized image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A side is 0 where the mode needs both, both sides are 0, <see cref="ResizeOptions.Mode"/>,
    /// <see cref="ResizeOptions.Filter"/> or <see cref="ResizeOptions.Anchor"/> is not a defined value, or the result
    /// would not fit in a single buffer.
    /// </exception>
    public RasterImage Resize(ResizeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfUndefined(options.Mode, nameof(options));
        ThrowIfUndefined(options.Filter, nameof(options));
        ThrowIfUndefined(options.Anchor, nameof(options));

        if (options.Width == 0 || options.Height == 0)
        {
            // One side derived from the aspect ratio: every allowed mode scales so the given side reaches its value.
            // Without upscaling, an image whose given side would grow is copied before the other side is derived,
            // so a huge requested side cannot overflow the derived one.
            (int w, int h) = ResolveBox(options);
            return ResizeOrCopy(w, h, options.Filter);
        }

        int boxWidth = options.Width;
        int boxHeight = options.Height;
        RgbaColor padColor = options.PadColor ?? DefaultBackground();

        switch (options.Mode)
        {
            case ResizeMode.Stretch:
                return ResizeOrCopy(boxWidth, boxHeight, options.Filter);

            case ResizeMode.Max:
            {
                (int w, int h) = FitSize(boxWidth, boxHeight, options.AllowUpscale);
                return ResizeOrCopy(w, h, options.Filter);
            }

            case ResizeMode.Min:
            {
                (int w, int h) = CoverSize(boxWidth, boxHeight, options.AllowUpscale);
                return ResizeOrCopy(w, h, options.Filter);
            }

            case ResizeMode.Crop:
            {
                (int w, int h) = CoverSize(boxWidth, boxHeight, options.AllowUpscale);
                int cropWidth = Math.Min(w, boxWidth);
                int cropHeight = Math.Min(h, boxHeight);
                int cropX = options.Anchor.OffsetX(w - cropWidth);
                int cropY = options.Anchor.OffsetY(h - cropHeight);
                if (w == Width && h == Height)
                {
                    return cropWidth == w && cropHeight == h ? CopyImageWithZeroPadding() : Crop(cropX, cropY, cropWidth, cropHeight);
                }

                // Resample only the kept window of the w x h scaled image: the memory is that of the result, never
                // that of the (possibly enormous) scaled image.
                return ResizeWindow(w, h, cropX, cropY, cropWidth, cropHeight, options.Filter);
            }

            case ResizeMode.Pad:
            {
                (int w, int h) = FitSize(boxWidth, boxHeight, options.AllowUpscale);
                ThrowIfBufferTooLarge(boxWidth, boxHeight, Format, nameof(options));
                RasterImage scaled = w == Width && h == Height ? this : Resize(w, h, options.Filter);
                return scaled.Pad(boxWidth, boxHeight, options.Anchor, padColor);
            }

            default: // BoxPad
                return Place(boxWidth, boxHeight, options.Anchor, padColor);
        }
    }

    /// <summary>
    /// Returns this image on a larger <paramref name="targetWidth"/> x <paramref name="targetHeight"/> canvas filled with
    /// <paramref name="backgroundColor"/>, placed at <paramref name="anchor"/>. The pixels are copied exactly.
    /// </summary>
    /// <remarks>
    /// The background is converted to this image's format as <see cref="SetPixel"/> would; null means
    /// <see cref="RgbaColor.Transparent"/> for the formats with alpha (<see cref="PixelFormatExtensions.HasAlpha"/>) and
    /// <see cref="RgbaColor.White"/> for the other formats. The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and
    /// XMP profiles (so its physical size grows with its pixel size). For <see cref="PixelFormat.Mono1"/> the image may
    /// land at any bit offset, and the padding bits at the end of each row of the result are zero. A target equal to
    /// the current size returns a copy.
    /// </remarks>
    /// <param name="targetWidth">The canvas width (at least <see cref="Width"/>).</param>
    /// <param name="targetHeight">The canvas height (at least <see cref="Height"/>).</param>
    /// <param name="anchor">Where the image sits on the canvas.</param>
    /// <param name="backgroundColor">The canvas color, or null for the format's default.</param>
    /// <returns>The padded image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A target side is smaller than the image, <paramref name="anchor"/> is not a defined
    /// <see cref="AnchorPosition"/>, or the result would not fit in a single buffer.
    /// </exception>
    public RasterImage Pad(int targetWidth, int targetHeight, AnchorPosition anchor = AnchorPosition.Center, RgbaColor? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(targetWidth, Width);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetHeight, Height);
        ThrowIfUndefined(anchor, nameof(anchor));
        ThrowIfBufferTooLarge(targetWidth, targetHeight, Format, nameof(targetWidth));

        return PlaceOnCanvas(
            targetWidth,
            targetHeight,
            anchor.OffsetX(targetWidth - Width),
            anchor.OffsetY(targetHeight - Height),
            backgroundColor ?? DefaultBackground());
    }

    /// <summary>
    /// Returns this image with borders of the given widths added on each side, filled with
    /// <paramref name="backgroundColor"/>; the result is <c>left + Width + right</c> x <c>top + Height + bottom</c>
    /// pixels, with this image's top-left pixel at (<paramref name="left"/>, <paramref name="top"/>).
    /// </summary>
    /// <remarks>
    /// As <see cref="Pad"/>: the background defaults to transparent for <see cref="PixelFormat.Rgba32"/> and white
    /// otherwise, resolution and profiles are kept, any <see cref="PixelFormat.Mono1"/> bit offset works and row padding
    /// bits are zero. All-zero borders return a copy.
    /// </remarks>
    /// <param name="left">The left border in pixels (0 or more).</param>
    /// <param name="top">The top border in pixels (0 or more).</param>
    /// <param name="right">The right border in pixels (0 or more).</param>
    /// <param name="bottom">The bottom border in pixels (0 or more).</param>
    /// <param name="backgroundColor">The border color, or null for the format's default.</param>
    /// <returns>The bordered image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A border is negative, or the result is larger than <see cref="int.MaxValue"/> pixels on a side or than a single buffer.
    /// </exception>
    public RasterImage PadBorders(int left, int top, int right, int bottom, RgbaColor? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(left);
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfNegative(right);
        ArgumentOutOfRangeException.ThrowIfNegative(bottom);

        long width = (long)Width + left + right;
        long height = (long)Height + top + bottom;
        if (width > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(right), "The padded width exceeds the largest supported size.");
        }

        if (height > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(bottom), "The padded height exceeds the largest supported size.");
        }

        ThrowIfBufferTooLarge((int)width, (int)height, Format, nameof(left));
        return PlaceOnCanvas((int)width, (int)height, left, top, backgroundColor ?? DefaultBackground());
    }

    /// <summary>
    /// Returns this image with a uniform border of <paramref name="border"/> pixels on every side; see
    /// <see cref="PadBorders(int, int, int, int, RgbaColor?)"/>.
    /// </summary>
    /// <param name="border">The border width in pixels (0 or more).</param>
    /// <param name="backgroundColor">The border color, or null for the format's default.</param>
    /// <returns>The bordered image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="border"/> is negative, or the result is too large.
    /// </exception>
    public RasterImage PadBorders(int border, RgbaColor? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(border);
        return PadBorders(border, border, border, border, backgroundColor);
    }

    /// <summary>The default fill color: transparent for <see cref="PixelFormat.Rgba32"/>, white otherwise.</summary>
    private RgbaColor DefaultBackground() => Format.HasAlpha() ? RgbaColor.Transparent : RgbaColor.White;

    /// <summary>The box of <paramref name="options"/>, with a 0 side derived from this image's aspect ratio.</summary>
    private (int Width, int Height) ResolveBox(ResizeOptions options)
    {
        int width = options.Width;
        int height = options.Height;
        if (width > 0 && height > 0)
        {
            return (width, height);
        }

        if (width == 0 && height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The resize box needs a width or a height greater than zero.");
        }

        if (options.Mode is not (ResizeMode.Stretch or ResizeMode.Max or ResizeMode.Min))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), $"{options.Mode} needs both a width and a height greater than zero (only Stretch, Max and Min derive a 0 side from the aspect ratio).");
        }

        if (options.Mode != ResizeMode.Stretch && !options.AllowUpscale && (width > Width || height > Height))
        {
            // The given side would grow: the image is kept as is (checked before deriving the other side).
            return (Width, Height);
        }

        return width == 0
            ? (RoundScaledChecked(Width, height, Height, nameof(options)), height)
            : (width, RoundScaledChecked(Height, width, Width, nameof(options)));
    }

    /// <summary>The aspect-preserving size that fits inside the box (capped at the current size without upscaling).</summary>
    private (int Width, int Height) FitSize(int boxWidth, int boxHeight, bool allowUpscale)
    {
        if (!allowUpscale && Width <= boxWidth && Height <= boxHeight)
        {
            return (Width, Height);
        }

        if ((long)boxWidth * Height <= (long)boxHeight * Width)
        {
            // Width is the limiting side.
            return (boxWidth, Math.Clamp(RoundScaled(Height, boxWidth, Width), 1, boxHeight));
        }

        return (Math.Clamp(RoundScaled(Width, boxHeight, Height), 1, boxWidth), boxHeight);
    }

    /// <summary>The aspect-preserving size that covers the box (capped at the current size without upscaling).</summary>
    private (int Width, int Height) CoverSize(int boxWidth, int boxHeight, bool allowUpscale)
    {
        // Covering scales by max(boxWidth / Width, boxHeight / Height), which exceeds 1 exactly when a box side exceeds
        // the image's; without upscaling that is decided before any (possibly overflowing) scaled side is computed.
        if (!allowUpscale && (boxWidth > Width || boxHeight > Height))
        {
            return (Width, Height);
        }

        int width;
        int height;
        if ((long)boxWidth * Height >= (long)boxHeight * Width)
        {
            // Matching the width needs the larger scale.
            width = boxWidth;
            height = Math.Max(boxHeight, RoundScaledChecked(Height, boxWidth, Width, nameof(boxWidth)));
        }
        else
        {
            height = boxHeight;
            width = Math.Max(boxWidth, RoundScaledChecked(Width, boxHeight, Height, nameof(boxHeight)));
        }

        return (width, height);
    }

    /// <summary>
    /// <c>Max(1, Round(size · numerator / denominator))</c> for positive arguments, halves away from zero, in exact
    /// integer arithmetic (so 45 · 7 / 10 = 31.5 rounds to 32); the result fits in an int by construction.
    /// </summary>
    private static int RoundScaled(int size, int numerator, int denominator) =>
        (int)Math.Max(1L, RoundRatio(size, numerator, denominator));

    /// <summary>As <see cref="RoundScaled"/>, rejecting results beyond <see cref="int.MaxValue"/>.</summary>
    private static int RoundScaledChecked(int size, int numerator, int denominator, string paramName)
    {
        long scaled = RoundRatio(size, numerator, denominator);
        if (scaled > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, "The resized image size exceeds the largest supported size.");
        }

        return (int)Math.Max(1L, scaled);
    }

    /// <summary>
    /// <c>Round(a · b / denominator)</c> for non-negative <paramref name="a"/> and <paramref name="b"/> and a positive
    /// <paramref name="denominator"/>, halves away from zero, exactly (the product of two ints always fits in a long).
    /// </summary>
    private static long RoundRatio(int a, int b, int denominator)
    {
        long quotient = Math.DivRem((long)a * b, denominator, out long remainder);
        return remainder * 2 >= denominator ? quotient + 1 : quotient;
    }

    /// <summary>
    /// The <paramref name="windowWidth"/> x <paramref name="windowHeight"/> region at (<paramref name="windowX"/>,
    /// <paramref name="windowY"/>) of this image resized to <paramref name="scaledWidth"/> x <paramref name="scaledHeight"/>,
    /// exactly as <c>Resize(scaledWidth, scaledHeight, filter).Crop(...)</c> but resampling only the window.
    /// </summary>
    private RasterImage ResizeWindow(int scaledWidth, int scaledHeight, int windowX, int windowY, int windowWidth, int windowHeight, ResizeFilter filter)
    {
        ThrowIfBufferTooLarge(windowWidth, windowHeight, Format, "options");
        byte[] pixels = RasterResizer.Resize(this, scaledWidth, scaledHeight, filter, windowX, windowY, windowWidth, windowHeight);
        return new RasterImage(windowWidth, windowHeight, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary><see cref="Resize(int, int, ResizeFilter)"/>, or a copy when the size does not change.</summary>
    private RasterImage ResizeOrCopy(int width, int height, ResizeFilter filter) =>
        width == Width && height == Height ? CopyImageWithZeroPadding() : Resize(width, height, filter);

    /// <summary>
    /// This image on a <paramref name="boxWidth"/> x <paramref name="boxHeight"/> canvas without scaling: each axis is
    /// padded at the anchor when the image is smaller, or cropped at the anchor when it is larger.
    /// </summary>
    private RasterImage Place(int boxWidth, int boxHeight, AnchorPosition anchor, RgbaColor background)
    {
        ThrowIfBufferTooLarge(boxWidth, boxHeight, Format, "options");

        int srcX = Width > boxWidth ? anchor.OffsetX(Width - boxWidth) : 0;
        int dstX = Width > boxWidth ? 0 : anchor.OffsetX(boxWidth - Width);
        int srcY = Height > boxHeight ? anchor.OffsetY(Height - boxHeight) : 0;
        int dstY = Height > boxHeight ? 0 : anchor.OffsetY(boxHeight - Height);
        int copyWidth = Math.Min(Width, boxWidth);
        int copyHeight = Math.Min(Height, boxHeight);

        RasterImage canvas = CreateCanvas(boxWidth, boxHeight, background);
        CopyRegionTo(canvas, srcX, srcY, dstX, dstY, copyWidth, copyHeight);
        return canvas;
    }

    /// <summary>This whole image copied onto a new canvas of the given size at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private RasterImage PlaceOnCanvas(int width, int height, int x, int y, RgbaColor background)
    {
        RasterImage canvas = CreateCanvas(width, height, background);
        CopyRegionTo(canvas, 0, 0, x, y, Width, Height);
        return canvas;
    }

    /// <summary>
    /// A new image of this image's format, resolution and profiles, every pixel set to <paramref name="background"/>
    /// (converted as <see cref="SetPixel"/> would), with zero <see cref="PixelFormat.Mono1"/> row padding.
    /// </summary>
    private RasterImage CreateCanvas(int width, int height, RgbaColor background)
    {
        var canvas = new RasterImage(width, height, Format, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
        FillCanvas(canvas, background);
        return canvas;
    }

    private static void FillCanvas(RasterImage canvas, RgbaColor background)
    {
        Span<byte> pixels = canvas._pixels;
        switch (canvas.Format)
        {
            case PixelFormat.Rgba32:
                if (background.R == background.G && background.G == background.B && background.B == background.A)
                {
                    pixels.Fill(background.R);
                    break;
                }

                FillPattern(pixels, [background.R, background.G, background.B, background.A]);
                break;
            case PixelFormat.Rgb24:
                if (background.R == background.G && background.G == background.B)
                {
                    pixels.Fill(background.R);
                    break;
                }

                // Rgb24 rows have no padding (stride = 3 · width), so the whole buffer is one run of pixels.
                FillPattern(pixels, [background.R, background.G, background.B]);
                break;
            case PixelFormat.Gray8:
                pixels.Fill(background.ToGray8());
                break;
            case PixelFormat.Mono1:
                if (background.ToGray8() >= 128)
                {
                    pixels.Fill(0xFF);
                    ZeroMono1Padding(canvas);
                }

                break;
            default:
            {
                // The other byte formats have no row padding, so the whole buffer is one run of pixels.
                Span<byte> pattern = stackalloc byte[8];
                int bytesPerPixel = canvas.Format.GetBytesPerPixel();
                PixelAccess.EncodeColor(background, canvas.Format, pattern);
                FillPattern(pixels, pattern[..bytesPerPixel]);
                break;
            }
        }
    }

    private static void FillPattern(Span<byte> pixels, ReadOnlySpan<byte> pattern)
    {
        if (pixels.Length < pattern.Length)
        {
            return;
        }

        // Seed one pixel, then double the filled prefix.
        pattern.CopyTo(pixels);
        int filled = pattern.Length;
        while (filled < pixels.Length)
        {
            int count = Math.Min(filled, pixels.Length - filled);
            pixels[..count].CopyTo(pixels[filled..]);
            filled += count;
        }
    }

    /// <summary>
    /// Copies the <paramref name="width"/> x <paramref name="height"/> region at (<paramref name="srcX"/>, <paramref name="srcY"/>)
    /// of this image to (<paramref name="dstX"/>, <paramref name="dstY"/>) of <paramref name="target"/> (same format;
    /// both regions in bounds). <see cref="PixelFormat.Mono1"/> regions may start at any bit on either side.
    /// </summary>
    private void CopyRegionTo(RasterImage target, int srcX, int srcY, int dstX, int dstY, int width, int height)
    {
        if (Format == PixelFormat.Mono1)
        {
            for (int row = 0; row < height; row++)
            {
                CopyBits(GetReadOnlyRowSpan(srcY + row), srcX, target.GetRowSpan(dstY + row), dstX, width);
            }

            return;
        }

        int bytesPerPixel = Format.GetBitsPerPixel() / 8;
        int length = width * bytesPerPixel;
        for (int row = 0; row < height; row++)
        {
            GetReadOnlyRowSpan(srcY + row).Slice(srcX * bytesPerPixel, length)
                .CopyTo(target.GetRowSpan(dstY + row).Slice(dstX * bytesPerPixel, length));
        }
    }

    /// <summary>
    /// Copies <paramref name="count"/> bits (most significant bit first) from bit <paramref name="srcBit"/> of
    /// <paramref name="src"/> to bit <paramref name="dstBit"/> of <paramref name="dst"/>, leaving the other bits of
    /// <paramref name="dst"/> unchanged. Works a destination byte at a time.
    /// </summary>
    internal static void CopyBits(ReadOnlySpan<byte> src, int srcBit, Span<byte> dst, int dstBit, int count)
    {
        while (count > 0)
        {
            int dstByte = dstBit >> 3;
            int dstOffset = dstBit & 7;
            int n = Math.Min(8 - dstOffset, count);

            // The next n source bits, aligned to the top of a byte.
            int srcByte = srcBit >> 3;
            int srcOffset = srcBit & 7;
            int bits = src[srcByte] << srcOffset;
            if (srcOffset + n > 8)
            {
                bits |= src[srcByte + 1] >> (8 - srcOffset);
            }

            int mask = (0xFF << (8 - n)) & 0xFF;
            bits &= mask;
            dst[dstByte] = (byte)((dst[dstByte] & ~(mask >> dstOffset)) | (bits >> dstOffset));

            srcBit += n;
            dstBit += n;
            count -= n;
        }
    }
}
