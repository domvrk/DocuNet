using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <content>
/// Composable, Transforms: resize, crop, trim, density changes, metadata stripping and dithered
/// conversion. Every method returns a newly allocated image and leaves this one unchanged, so calls chain:
/// <c>image.Trim().ResizeToFit(800, 600).WithResolution(150)</c>.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>The pixels from which <see cref="Trim"/> skips blocks (256 × 256): for less, compiling that code takes longer than it saves.</summary>
    private const int MinTrimSkipPixels = 1 << 16;

    /// <summary>
    /// The fewest and most pixels that <see cref="Trim"/> tests one by one before it tries to skip blocks again. The number
    /// doubles each time none can be skipped, so a noisy border costs no more than testing every pixel.
    /// </summary>
    private const int MinTrimRun = 16;
    private const int MaxTrimRun = 1024;

    /// <summary>
    /// Returns this image resampled to exactly <paramref name="width"/> x <paramref name="height"/> pixels (the aspect
    /// ratio is not preserved; see <see cref="ResizeToFit"/> for that).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ResizeFilter.NearestNeighbor"/> samples source pixels directly. The other filters run a separable
    /// two-pass convolution (one axis, then the other, ordered to keep the working memory small); when shrinking, their support is widened by the shrink ratio
    /// so the result is anti-aliased. <see cref="ResizeFilter.Bicubic"/> is the Catmull-Rom spline.
    /// </para>
    /// <para>
    /// <see cref="PixelFormat.Rgba32"/> is filtered in premultiplied alpha, so transparent pixels do not bleed their
    /// (invisible) color into opaque neighbors; pixels whose resampled alpha rounds to zero become transparent black.
    /// <see cref="PixelFormat.Mono1"/> is filtered as gray intensity and thresholded at 128 (nearest neighbor copies
    /// bits); the padding bits at the end of each row of the result are zero.
    /// </para>
    /// <para>
    /// The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles, so its
    /// physical size in points changes with its pixel size (use <see cref="Resample(double, double, ResizeFilter)"/>
    /// to keep the physical size, up to pixel rounding, and change the resolution instead).
    /// </para>
    /// </remarks>
    /// <param name="width">The new width in pixels (greater than zero).</param>
    /// <param name="height">The new height in pixels (greater than zero).</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The resized image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="width"/> or <paramref name="height"/> is not positive, <paramref name="filter"/> is not a defined
    /// <see cref="ResizeFilter"/>, or the resized image would not fit in a single buffer.
    /// </exception>
    public RasterImage Resize(int width, int height, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ThrowIfUndefined(filter, nameof(filter));
        ThrowIfBufferTooLarge(width, height, Format, nameof(width));

        byte[] pixels = RasterResizer.Resize(this, width, height, filter);
        return new RasterImage(width, height, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary>
    /// Returns this image scaled by <paramref name="scale"/> on both axes (0.5 halves it, 2 doubles it), as
    /// <see cref="Resize(int, int, ResizeFilter)"/> to <c>Max(1, Round(Width * scale))</c> x
    /// <c>Max(1, Round(Height * scale))</c> pixels (rounding halves away from zero).
    /// </summary>
    /// <param name="scale">The scale factor (finite, greater than zero).</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The resized image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="scale"/> is not a finite positive number or makes a side larger than <see cref="int.MaxValue"/>,
    /// <paramref name="filter"/> is not a defined <see cref="ResizeFilter"/>, or the resized image would not fit in a
    /// single buffer.
    /// </exception>
    public RasterImage Resize(double scale, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        Guard.ThrowIfNotFinitePositive(scale);
        ThrowIfUndefined(filter, nameof(filter));
        return Resize(ScaleDimension(Width, scale, nameof(scale)), ScaleDimension(Height, scale, nameof(scale)), filter);
    }

    /// <summary>
    /// Returns this image scaled, keeping its aspect ratio, to the largest size that fits within
    /// <paramref name="maxWidth"/> x <paramref name="maxHeight"/> pixels.
    /// </summary>
    /// <remarks>
    /// The limiting side becomes exactly its maximum and the other side is rounded (at least 1 pixel). When
    /// <paramref name="allowUpscale"/> is false and the image already fits, a copy of it is returned unchanged (pixels
    /// copied, with the padding bits at the end of each <see cref="PixelFormat.Mono1"/> row zeroed; format, resolution
    /// and ICC, EXIF and XMP profiles kept). Otherwise this works as
    /// <see cref="Resize(int, int, ResizeFilter)"/>.
    /// </remarks>
    /// <param name="maxWidth">The largest allowed width in pixels (greater than zero).</param>
    /// <param name="maxHeight">The largest allowed height in pixels (greater than zero).</param>
    /// <param name="filter">The resampling filter.</param>
    /// <param name="allowUpscale">True to enlarge an image smaller than the box so that it touches it.</param>
    /// <returns>The resized image (or a copy).</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxWidth"/> or <paramref name="maxHeight"/> is not positive, <paramref name="filter"/> is not a
    /// defined <see cref="ResizeFilter"/>, or the resized image would not fit in a single buffer.
    /// </exception>
    public RasterImage ResizeToFit(int maxWidth, int maxHeight, ResizeFilter filter = ResizeFilter.Lanczos3, bool allowUpscale = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHeight);
        ThrowIfUndefined(filter, nameof(filter));

        if (!allowUpscale && Width <= maxWidth && Height <= maxHeight)
        {
            return CopyImageWithZeroPadding();
        }

        int width;
        int height;
        if ((long)maxWidth * Height <= (long)maxHeight * Width)
        {
            // Width is the limiting side.
            width = maxWidth;
            height = Math.Clamp((int)Math.Round((double)Height * maxWidth / Width, MidpointRounding.AwayFromZero), 1, maxHeight);
        }
        else
        {
            height = maxHeight;
            width = Math.Clamp((int)Math.Round((double)Width * maxHeight / Height, MidpointRounding.AwayFromZero), 1, maxWidth);
        }

        return Resize(width, height, filter);
    }

    /// <summary>
    /// Returns the <paramref name="width"/> x <paramref name="height"/> region of this image whose top-left pixel is
    /// (<paramref name="x"/>, <paramref name="y"/>), in a newly allocated image.
    /// </summary>
    /// <remarks>
    /// The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles. For
    /// <see cref="PixelFormat.Mono1"/>, any <paramref name="x"/> works (not just multiples of 8), and the padding bits
    /// at the end of each row of the result are zero.
    /// </remarks>
    /// <param name="x">The left edge (0 .. <c>Width - 1</c>).</param>
    /// <param name="y">The top edge (0 .. <c>Height - 1</c>).</param>
    /// <param name="width">The region width (1 .. <c>Width - x</c>).</param>
    /// <param name="height">The region height (1 .. <c>Height - y</c>).</param>
    /// <returns>The cropped image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The region is empty or not entirely inside the image.</exception>
    public RasterImage Crop(int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Width);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, Width - x);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, Height - y);

        var result = new RasterImage(width, height, Format, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
        if (Format == PixelFormat.Mono1)
        {
            CropMono1(x, y, result);
            return result;
        }

        int bytesPerPixel = Format.GetBitsPerPixel() / 8;
        int offset = x * bytesPerPixel;
        int length = width * bytesPerPixel;
        for (int row = 0; row < height; row++)
        {
            GetReadOnlyRowSpan(y + row).Slice(offset, length).CopyTo(result.GetRowSpan(row));
        }

        return result;
    }

    /// <summary>Copies the bits of a <see cref="PixelFormat.Mono1"/> region starting at any bit offset.</summary>
    private void CropMono1(int x, int y, RasterImage result)
    {
        int shift = x & 7;
        int firstByte = x >> 3;
        int dstStride = result.Stride;
        int padBits = (dstStride * 8) - result.Width;
        byte lastByteMask = (byte)(0xFF << padBits);

        for (int row = 0; row < result.Height; row++)
        {
            ReadOnlySpan<byte> src = GetReadOnlyRowSpan(y + row);
            Span<byte> dst = result.GetRowSpan(row);
            for (int d = 0; d < dstStride; d++)
            {
                int s = firstByte + d;
                int high = src[s] << shift;
                int low = shift != 0 && s + 1 < src.Length ? src[s + 1] >> (8 - shift) : 0;
                dst[d] = (byte)(high | low);
            }

            dst[dstStride - 1] &= lastByteMask;
        }
    }

    /// <summary>
    /// Returns this image with the uniform border removed from all four sides:
    /// the largest run of outer rows and columns whose every pixel matches the background color.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The background is <paramref name="backgroundColor"/>, first converted to this image's format as
    /// <see cref="SetPixel"/> would (alpha dropped for <c>Rgb24</c>, BT.601 gray for <c>Gray8</c>, gray thresholded at
    /// 128 for <c>Mono1</c>), or the top-left pixel (0, 0) when it is null.
    /// </para>
    /// <para>
    /// A pixel matches when its normalized Euclidean distance to the background is at most
    /// <c>fuzzPercent / 100</c>: <c>sqrt((dR² + dG² + dB² + dA²) / (4 × 255²))</c> for <c>Rgba32</c>,
    /// <c>sqrt((dR² + dG² + dB²) / (3 × 255²))</c> for <c>Rgb24</c>, and <c>|dGray| / 255</c> for <c>Gray8</c> and
    /// <c>Mono1</c>, where each d is the difference of 8-bit channel values. For <c>Rgba32</c>, any two fully
    /// transparent pixels (<c>A == 0</c>) always match regardless of their hidden RGB values. With a fuzz of 0 only
    /// exact matches (and fully transparent pairs) count. The other formats follow the same rule with their own channels:
    /// <c>Bgra32</c>/<c>Bgr24</c> as <c>Rgba32</c>/<c>Rgb24</c>, <c>GrayAlpha16</c> over gray and alpha, and the 16-bit
    /// formats with 16-bit differences over <c>65535²</c> (the default background is then read at full precision with
    /// <see cref="GetPixel64"/>, and a given 8-bit color is widened by × 257).
    /// </para>
    /// <para>
    /// When every pixel matches (a uniform image), a copy of the whole image is returned rather than an empty one
    /// (with the padding bits at the end of each <see cref="PixelFormat.Mono1"/> row zeroed, as in a cropped result).
    /// The result keeps <see cref="Format"/>, <see cref="DpiX"/>, <see cref="DpiY"/> and the ICC, EXIF and XMP profiles.
    /// </para>
    /// </remarks>
    /// <param name="fuzzPercent">The color tolerance, from 0 (exact) to 100 (anything matches).</param>
    /// <param name="backgroundColor">The border color, or null to use the top-left pixel.</param>
    /// <returns>The trimmed image (or a copy).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fuzzPercent"/> is not a finite number from 0 to 100.</exception>
    public RasterImage Trim(double fuzzPercent = 0.0, RgbaColor? backgroundColor = null)
    {
        if (!double.IsFinite(fuzzPercent) || fuzzPercent < 0 || fuzzPercent > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(fuzzPercent), fuzzPercent, "The fuzz must be a finite percentage from 0 to 100.");
        }

        var matcher = new TrimMatcher(Format, backgroundColor is { } color ? Rgba64Color.FromRgbaColor(color) : GetPixel64(0, 0), fuzzPercent);
        TrimBlockSkipper skipper = (long)Width * Height >= MinTrimSkipPixels ? matcher.CreateBlockSkipper() : default;

        int top = 0;
        while (top < Height && RowMatches(matcher, skipper, top))
        {
            top++;
        }

        if (top == Height)
        {
            return CopyImageWithZeroPadding();
        }

        int bottom = Height - 1;
        while (RowMatches(matcher, skipper, bottom))
        {
            bottom--;
        }

        (int left, int right) = FindContentColumns(matcher, skipper, top, bottom);
        return Crop(left, top, right - left + 1, bottom - top + 1);
    }

    private bool RowMatches(in TrimMatcher matcher, in TrimBlockSkipper skipper, int y) =>
        FirstMismatch(matcher, skipper, GetReadOnlyRowSpan(y), Width) == Width;

    /// <summary>The leftmost and rightmost columns holding a non-matching pixel within rows <paramref name="top"/>..<paramref name="bottom"/>.</summary>
    private (int Left, int Right) FindContentColumns(in TrimMatcher matcher, in TrimBlockSkipper skipper, int top, int bottom)
    {
        int left = Width;
        int right = -1;
        for (int y = top; y <= bottom; y++)
        {
            ReadOnlySpan<byte> row = GetReadOnlyRowSpan(y);
            left = FirstMismatch(matcher, skipper, row, left);
            right = LastMismatch(matcher, skipper, row, right);
        }

        return (left, right);
    }

    /// <summary>The first non-matching column before <paramref name="limit"/>, or <paramref name="limit"/>.</summary>
    private static int FirstMismatch(in TrimMatcher matcher, in TrimBlockSkipper skipper, ReadOnlySpan<byte> row, int limit)
    {
        int x = 0;
        int run = MinTrimRun;
        while (x < limit)
        {
            int next = skipper.SkipForward(row, x, limit);
            run = next == x ? Math.Min(run * 2, MaxTrimRun) : MinTrimRun;
            x = next;
            for (int end = TrimRunEnd(x, run, limit); x < end; x++)
            {
                if (!matcher.Matches(row, x))
                {
                    return x;
                }
            }
        }

        return limit;
    }

    /// <summary>
    /// The column <paramref name="run"/> after <paramref name="x"/>, at most <paramref name="limit"/> (which is not before
    /// <paramref name="x"/>). A 1-bit row can be <see cref="int.MaxValue"/> wide, where <c>x + run</c> would overflow.
    /// </summary>
    internal static int TrimRunEnd(int x, int run, int limit) => x + Math.Min(run, limit - x);

    /// <summary>The last non-matching column after <paramref name="limit"/>, or <paramref name="limit"/>.</summary>
    private int LastMismatch(in TrimMatcher matcher, in TrimBlockSkipper skipper, ReadOnlySpan<byte> row, int limit)
    {
        int x = Width - 1;
        int run = MinTrimRun;
        while (x > limit)
        {
            int next = skipper.SkipBackward(row, x, limit);
            run = next == x ? Math.Min(run * 2, MaxTrimRun) : MinTrimRun;
            x = next;
            for (int end = Math.Max(x - run, limit); x > end; x--)
            {
                if (!matcher.Matches(row, x))
                {
                    return x;
                }
            }
        }

        return limit;
    }

    /// <summary>
    /// Returns a copy of this image (pixels and the ICC, EXIF and XMP profiles included) with its resolution metadata set to
    /// <paramref name="dpiX"/> x <paramref name="dpiY"/>, without changing any pixel. The physical size in points
    /// changes accordingly.
    /// </summary>
    /// <param name="dpiX">The horizontal resolution (finite, greater than zero).</param>
    /// <param name="dpiY">The vertical resolution (finite, greater than zero).</param>
    /// <returns>The copy with the new resolution.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A resolution is not a finite number greater than zero.</exception>
    public RasterImage WithResolution(double dpiX, double dpiY)
    {
        Guard.ThrowIfNotFinitePositive(dpiX);
        Guard.ThrowIfNotFinitePositive(dpiY);
        return new RasterImage(Width, Height, Format, CopyPixels(), dpiX, dpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary>
    /// Returns a copy of this image with both resolutions set to <paramref name="dpi"/>, without changing any pixel;
    /// see <see cref="WithResolution(double, double)"/>.
    /// </summary>
    /// <param name="dpi">The resolution (finite, greater than zero).</param>
    /// <returns>The copy with the new resolution.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="dpi"/> is not a finite number greater than zero.</exception>
    public RasterImage WithResolution(double dpi)
    {
        Guard.ThrowIfNotFinitePositive(dpi);
        return WithResolution(dpi, dpi);
    }

    /// <summary>
    /// Returns this image resampled to a new resolution while keeping its physical size approximately (exactly only
    /// when the scaled sides are whole numbers, since each side is rounded to whole pixels and kept at least 1 pixel):
    /// the width is scaled by <c>dpiX / DpiX</c> and the height by <c>dpiY / DpiY</c> (rounded, at least 1 pixel),
    /// the pixels are resized with <paramref name="filter"/> as in
    /// <see cref="Resize(int, int, ResizeFilter)"/>, and the result's resolution is <paramref name="dpiX"/> x
    /// <paramref name="dpiY"/>. The format and the ICC, EXIF and XMP profiles are kept.
    /// </summary>
    /// <param name="dpiX">The new horizontal resolution (finite, greater than zero).</param>
    /// <param name="dpiY">The new vertical resolution (finite, greater than zero).</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The resampled image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A resolution is not a finite positive number or makes a side larger than <see cref="int.MaxValue"/>,
    /// <paramref name="filter"/> is not a defined <see cref="ResizeFilter"/>, or the resampled image would not fit in a
    /// single buffer.
    /// </exception>
    // A literal 0 converts implicitly to any enum, so without the priority Resample(150, 0) would bind to
    // Resample(double, ResizeFilter) and silently mean NearestNeighbor instead of rejecting dpiY = 0.
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public RasterImage Resample(double dpiX, double dpiY, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        Guard.ThrowIfNotFinitePositive(dpiX);
        Guard.ThrowIfNotFinitePositive(dpiY);
        ThrowIfUndefined(filter, nameof(filter));

        int width = ScaleDimension(Width, dpiX / DpiX, nameof(dpiX));
        int height = ScaleDimension(Height, dpiY / DpiY, nameof(dpiY));
        return Resize(width, height, filter).WithResolutionSharingBuffer(dpiX, dpiY);
    }

    /// <summary>
    /// Returns this image resampled to <paramref name="dpi"/> on both axes, keeping its physical size approximately
    /// (sides are rounded to whole pixels, at least 1); see
    /// <see cref="Resample(double, double, ResizeFilter)"/>.
    /// </summary>
    /// <param name="dpi">The new resolution (finite, greater than zero).</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The resampled image.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="dpi"/> is not a finite positive number or makes a side larger than <see cref="int.MaxValue"/>,
    /// <paramref name="filter"/> is not a defined <see cref="ResizeFilter"/>, or the resampled image would not fit in a
    /// single buffer.
    /// </exception>
    public RasterImage Resample(double dpi, ResizeFilter filter = ResizeFilter.Lanczos3)
    {
        Guard.ThrowIfNotFinitePositive(dpi);
        return Resample(dpi, dpi, filter);
    }

    /// <summary>
    /// Returns a copy of this image without embedded metadata or profiles: the ICC, EXIF and XMP profiles are all
    /// dropped (so <see cref="Orientation"/> becomes null); pixels, format and resolution are kept.
    /// </summary>
    /// <returns>The stripped copy.</returns>
    public RasterImage Strip() => CopyWithMetadata(icc: null, exif: null, xmp: null);

    /// <summary>
    /// Converts this image to <paramref name="targetFormat"/>, optionally dithering when the target is
    /// <see cref="PixelFormat.Mono1"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With <see cref="DitherMode.None"/>, a target other than <see cref="PixelFormat.Mono1"/>, or a source that is
    /// already <see cref="PixelFormat.Mono1"/>, this is exactly <see cref="ConvertTo(PixelFormat, byte)"/>. Otherwise each
    /// row is reduced to BT.601 gray luminance (alpha is ignored, as in <see cref="ConvertTo(PixelFormat, byte)"/>) and:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// The error-diffusion modes (<see cref="DitherMode.FloydSteinberg"/>, <see cref="DitherMode.Atkinson"/>,
    /// <see cref="DitherMode.JarvisJudiceNinke"/>, <see cref="DitherMode.Stucki"/>) scan each row left to right; a pixel
    /// becomes white when its gray value plus the error it received is at least <paramref name="monoThreshold"/>, and its
    /// thresholding error is spread to unprocessed neighbors with the mode's weights (Floyd–Steinberg: 7/16 right, 3/16
    /// below left, 5/16 below and 1/16 below right).
    /// </description></item>
    /// <item><description>
    /// The ordered modes (<see cref="DitherMode.Bayer4x4"/>, <see cref="DitherMode.Bayer8x8"/>) compare each pixel with
    /// the cell of the n × n Bayer matrix at <c>(x mod n, y mod n)</c>: cell k (of n²) sits at
    /// <c>u = (k + 0.5) / n²</c>, and its threshold rises linearly from 0 at u = 0 to <paramref name="monoThreshold"/> at
    /// u = ½ and on to 255 at u = 1; a pixel is white when its gray value is at least its cell's threshold.
    /// </description></item>
    /// </list>
    /// <para>
    /// For every mode, solid white stays exact for every threshold, and solid black stays exact for any positive threshold
    /// (<c>monoThreshold &gt; 0</c>); at <c>monoThreshold == 0</c> a luminance of 0 already meets <c>&gt;= 0</c>, so
    /// black pixels that have not received negative error (such as the top-left one) threshold to white. The
    /// padding bits at the end of each row are zero, the ICC profile is kept only for a gray source, and the EXIF and XMP profiles are kept.
    /// </para>
    /// </remarks>
    /// <param name="targetFormat">The pixel format to convert to.</param>
    /// <param name="dither">The dithering mode (used only for a <see cref="PixelFormat.Mono1"/> target).</param>
    /// <param name="monoThreshold">The gray level at and above which a <see cref="PixelFormat.Mono1"/> pixel is white.</param>
    /// <returns>The converted image, with a newly allocated buffer.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="targetFormat"/> is not a defined <see cref="PixelFormat"/> or <paramref name="dither"/> is not a
    /// defined <see cref="DitherMode"/>.
    /// </exception>
    public RasterImage ConvertTo(PixelFormat targetFormat, DitherMode dither, byte monoThreshold = 128)
    {
        ThrowIfUndefined(targetFormat, nameof(targetFormat));
        ThrowIfUndefined(dither, nameof(dither));

        if (dither == DitherMode.None || targetFormat != PixelFormat.Mono1 || Format == PixelFormat.Mono1)
        {
            return ConvertTo(targetFormat, monoThreshold);
        }

        return new RasterImage(Width, Height, PixelFormat.Mono1, RasterDither.Dither(this, dither, monoThreshold), DpiX, DpiY)
        {
            IccProfileData = IsSameColorFamily(Format, PixelFormat.Mono1) ? IccProfileData : null,
            ExifProfileData = ExifProfileData,
            XmpProfileData = XmpProfileData,
        };
    }

    /// <summary>
    /// A copy of this image (pixels copied; format, resolution and ICC, EXIF and XMP profiles kept) whose <see cref="PixelFormat.Mono1"/>
    /// row padding bits are zero, like every other transform result. This image's buffer is not modified.
    /// </summary>
    private RasterImage CopyImageWithZeroPadding()
    {
        byte[] pixels = CopyPixels();
        int padBits = (Stride * 8) - Width;
        if (Format == PixelFormat.Mono1 && padBits > 0)
        {
            byte lastByteMask = (byte)(0xFF << padBits);
            for (int y = 0; y < Height; y++)
            {
                pixels[(y * Stride) + (Stride - 1)] &= lastByteMask;
            }
        }

        return new RasterImage(Width, Height, Format, pixels, DpiX, DpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };
    }

    /// <summary><c>Max(1, Round(size * factor))</c> (halves away from zero), rejecting results beyond <see cref="int.MaxValue"/>.</summary>
    private static int ScaleDimension(int size, double factor, string paramName)
    {
        double scaled = Math.Round(size * factor, MidpointRounding.AwayFromZero);
        if (scaled > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(paramName, factor, "The scaled image size exceeds the largest supported size.");
        }

        return Math.Max(1, (int)scaled);
    }

    /// <summary>Throws unless a <paramref name="width"/> x <paramref name="height"/> image of <paramref name="format"/> fits in one array.</summary>
    private static void ThrowIfBufferTooLarge(int width, int height, PixelFormat format, string paramName)
    {
        // Mono1's stride never overflows; the byte formats are computed in long so they cannot either.
        long stride = format == PixelFormat.Mono1
            ? format.CalculateStride(width)
            : (long)(format.GetBitsPerPixel() / 8) * width;

        if (stride > Array.MaxLength / height)
        {
            throw new ArgumentOutOfRangeException(
                paramName, $"A {width}x{height} {format} image is larger than the largest supported pixel buffer.");
        }
    }

    private static void ThrowIfUndefined<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"The value is not a defined {typeof(TEnum).Name}.");
        }
    }

    /// <summary>
    /// Compares pixels in an image's native format with a background color, within a fuzz tolerance measured on the
    /// format's own channel scale (8 or 16 bits); gray formats compare the gray level (and alpha), and any two fully
    /// transparent pixels match.
    /// </summary>
    private readonly struct TrimMatcher
    {
        private readonly PixelFormat _format;
        private readonly int _r;
        private readonly int _g;
        private readonly int _b;
        private readonly int _a;

        /// <summary>The largest matching sum of squared channel differences.</summary>
        private readonly double _limit;

        public TrimMatcher(PixelFormat format, Rgba64Color background, double fuzzPercent)
        {
            _format = format;
            bool wide = format.Is16Bit();
            RgbaColor narrow = background.ToRgbaColor();
            _r = wide ? background.R : narrow.R;
            _g = wide ? background.G : narrow.G;
            _b = wide ? background.B : narrow.B;
            _a = wide ? background.A : narrow.A;
            if (format.IsGrayFamily())
            {
                _r = _b = _g = format switch
                {
                    PixelFormat.Mono1 => narrow.ToGray8() >= 128 ? 255 : 0,
                    PixelFormat.Gray16 => background.ToGray16(),
                    _ => narrow.ToGray8(),
                };
            }

            // fuzz/100 >= sqrt(sum / (channels * max²))  <=>  sum <= (fuzz/100)² * channels * max². A relative slack
            // absorbs the rounding of fuzz/100, so a tolerance that is exactly met still matches.
            double max = wide ? 65535.0 : 255.0;
            double fraction = fuzzPercent / 100.0;
            _limit = fraction * fraction * format.GetChannelCount() * max * max * (1 + 1e-12);
        }

        /// <summary>Creates the quick test for blocks whose every pixel <see cref="Matches"/> accepts.</summary>
        public TrimBlockSkipper CreateBlockSkipper()
        {
            // The largest difference that still matches when every channel has it.
            int channels = _format.GetChannelCount();
            int max = _format.Is16Bit() ? 65535 : 255;
            int tolerance = (int)Math.Min(Math.Sqrt(_limit / channels) + 1, max);
            while ((double)channels * tolerance * tolerance > _limit)
            {
                tolerance--;
            }

            int scale = 65535 / max;
            var background = new Rgba64Color((ushort)(_r * scale), (ushort)(_g * scale), (ushort)(_b * scale), (ushort)(_a * scale));
            return new TrimBlockSkipper(_format, background, (ushort)(tolerance * scale));
        }

        public bool Matches(ReadOnlySpan<byte> row, int x)
        {
            long sum;
            switch (_format)
            {
                case PixelFormat.Rgba32:
                {
                    int i = x * 4;
                    if (_a == 0 && row[i + 3] == 0)
                    {
                        return true;
                    }

                    sum = Square(row[i] - _r) + Square(row[i + 1] - _g) + Square(row[i + 2] - _b) + Square(row[i + 3] - _a);
                    break;
                }
                case PixelFormat.Rgb24:
                {
                    int i = x * 3;
                    sum = Square(row[i] - _r) + Square(row[i + 1] - _g) + Square(row[i + 2] - _b);
                    break;
                }
                case PixelFormat.Gray8:
                    sum = Square(row[x] - _g);
                    break;
                case PixelFormat.Mono1:
                    sum = Square((((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? 255 : 0) - _g);
                    break;
                case PixelFormat.Gray16:
                    sum = Square(PixelAccess.ReadU16(row, x * 2) - _g);
                    break;
                case PixelFormat.GrayAlpha16:
                {
                    int gray = row[x * 2];
                    int alpha = row[(x * 2) + 1];
                    if (_a == 0 && alpha == 0)
                    {
                        return true;
                    }

                    sum = Square(gray - _g) + Square(alpha - _a);
                    break;
                }
                case PixelFormat.Rgb48:
                case PixelFormat.Rgba64:
                {
                    Rgba64Color c = PixelAccess.Read64(row, _format, x);
                    if (_format == PixelFormat.Rgba64 && _a == 0 && c.A == 0)
                    {
                        return true;
                    }

                    sum = Square(c.R - _r) + Square(c.G - _g) + Square(c.B - _b) + (_format == PixelFormat.Rgba64 ? Square(c.A - _a) : 0);
                    break;
                }
                default:
                {
                    // Bgra32, Bgr24: compared in R, G, B, A order.
                    RgbaColor c = PixelAccess.Read(row, _format, x);
                    if (_format == PixelFormat.Bgra32 && _a == 0 && c.A == 0)
                    {
                        return true;
                    }

                    sum = Square(c.R - _r) + Square(c.G - _g) + Square(c.B - _b) + (_format == PixelFormat.Bgra32 ? Square(c.A - _a) : 0);
                    break;
                }
            }

            return sum <= _limit;
        }

        private static long Square(int value) => (long)value * value;
    }
}
