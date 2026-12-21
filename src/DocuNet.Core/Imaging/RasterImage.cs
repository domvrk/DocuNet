using DocuNet.Core.Internal;

namespace DocuNet.Core.Imaging;

/// <summary>
/// Canonical in-memory raster image buffer shared across all DocuNet codecs and renderers.
/// Origin (0, 0) is the top-left pixel. Rows are stored contiguously in <see cref="Data"/>.
/// </summary>
public sealed partial class RasterImage
{
    private readonly byte[] _pixels;

    /// <summary>The embedded ICC profile, never mutated once assigned (so instances may share it), or null.</summary>
    private byte[]? IccProfileData { get; init; }

    /// <summary>Width in pixels.</summary>
    public int Width { get; }

    /// <summary>Height in pixels.</summary>
    public int Height { get; }

    /// <summary>The pixel layout of <see cref="Data"/>.</summary>
    public PixelFormat Format { get; }

    /// <summary>Bytes per row in <see cref="Data"/> (rows are padded to whole bytes for <see cref="PixelFormat.Mono1"/>).</summary>
    public int Stride { get; }

    /// <summary>Horizontal resolution in dots per inch (defaults to 72 DPI, matching PDF points).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number greater than zero.</exception>
    public double DpiX
    {
        get => _dpiX;
        init => _dpiX = Guard.ThrowIfNotFinitePositive(value);
    }

    /// <summary>Vertical resolution in dots per inch (defaults to 72 DPI, matching PDF points).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number greater than zero.</exception>
    public double DpiY
    {
        get => _dpiY;
        init => _dpiY = Guard.ThrowIfNotFinitePositive(value);
    }

    private readonly double _dpiX = 72.0;
    private readonly double _dpiY = 72.0;

    /// <summary>Physical width in PDF points (1/72 inch).</summary>
    public double WidthPoints => Width * 72.0 / DpiX;

    /// <summary>Physical height in PDF points (1/72 inch).</summary>
    public double HeightPoints => Height * 72.0 / DpiY;

    /// <summary>Raw pixel buffer (row-major, tightly packed per <see cref="Stride"/>).</summary>
    public Span<byte> Data => _pixels;

    /// <summary>Read-only view of the raw pixel buffer.</summary>
    public ReadOnlySpan<byte> ReadOnlyData => _pixels;

    /// <summary>
    /// True when the image carries an embedded ICC color profile describing how its pixel values map to colors.
    /// Without one, pixels are assumed to be sRGB (or sRGB-gamma gray).
    /// </summary>
    public bool HasIccProfile => IccProfileData is not null;

    /// <summary>
    /// The raw bytes of the embedded ICC profile (ICC.1), or an empty span when there is none. The profile is opaque
    /// at this level: codecs preserve it, and <c>DocuNet.Imaging.Color</c> parses and applies it.
    /// </summary>
    public ReadOnlySpan<byte> IccProfile => IccProfileData;

    /// <summary>Returns a copy of the embedded ICC profile bytes, or null when the image has none.</summary>
    public byte[]? GetIccProfileBytes() => IccProfileData is { } profile ? (byte[])profile.Clone() : null;

    /// <summary>Creates a blank image (all bytes zero) with a newly allocated pixel buffer.</summary>
    /// <param name="width">Width in pixels (greater than zero).</param>
    /// <param name="height">Height in pixels (greater than zero).</param>
    /// <param name="format">The pixel layout.</param>
    /// <param name="dpiX">Horizontal resolution (finite, greater than zero).</param>
    /// <param name="dpiY">Vertical resolution (finite, greater than zero).</param>
    /// <exception cref="ArgumentOutOfRangeException">A size or resolution is out of range.</exception>
    public RasterImage(int width, int height, PixelFormat format, double dpiX = 72.0, double dpiY = 72.0)
        : this(width, height, format, new byte[format.CalculateBufferSize(width, height)], dpiX, dpiY)
    {
    }

    /// <summary>Creates an image over an existing pixel buffer.</summary>
    /// <remarks>
    /// <b>The buffer is aliased, not copied:</b> the image uses <paramref name="pixelBuffer"/> itself as its storage, so
    /// writes through <see cref="Data"/> or <see cref="SetPixel"/> change the caller's array, and any later change the
    /// caller makes to the array changes the image. Do not modify (or reuse, e.g. return to a pool) the array after
    /// handing it over unless that sharing is intended; pass a copy (<c>(byte[])buffer.Clone()</c>) to keep them independent.
    /// </remarks>
    /// <param name="width">Width in pixels (greater than zero).</param>
    /// <param name="height">Height in pixels (greater than zero).</param>
    /// <param name="format">The pixel layout.</param>
    /// <param name="pixelBuffer">
    /// Row-major pixels laid out per <see cref="PixelFormat"/> and <see cref="Stride"/>; at least
    /// <see cref="PixelFormatExtensions.CalculateBufferSize"/> bytes. Used directly as the image's storage.
    /// </param>
    /// <param name="dpiX">Horizontal resolution (finite, greater than zero).</param>
    /// <param name="dpiY">Vertical resolution (finite, greater than zero).</param>
    /// <exception cref="ArgumentOutOfRangeException">A size or resolution is out of range.</exception>
    /// <exception cref="ArgumentException"><paramref name="pixelBuffer"/> is too small.</exception>
    public RasterImage(int width, int height, PixelFormat format, byte[] pixelBuffer, double dpiX = 72.0, double dpiY = 72.0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Guard.ThrowIfNotFinitePositive(dpiX);
        Guard.ThrowIfNotFinitePositive(dpiY);
        ArgumentNullException.ThrowIfNull(pixelBuffer);

        int expectedSize = format.CalculateBufferSize(width, height);
        if (pixelBuffer.Length < expectedSize)
        {
            throw new ArgumentException(
                $"Pixel buffer is too small for {width}x{height} {format}. Expected at least {expectedSize} bytes, got {pixelBuffer.Length}.",
                nameof(pixelBuffer));
        }

        Width = width;
        Height = height;
        Format = format;
        Stride = format.CalculateStride(width);
        DpiX = dpiX;
        DpiY = dpiY;
        _pixels = pixelBuffer;
    }

    /// <summary>
    /// Returns an image with this image's pixels and a different resolution, without copying: the result shares this
    /// image's buffer. For callers that own a freshly decoded image and discard it afterwards.
    /// </summary>
    internal RasterImage WithResolutionSharingBuffer(double dpiX, double dpiY) =>
        new(Width, Height, Format, _pixels, dpiX, dpiY) { IccProfileData = IccProfileData, ExifProfileData = ExifProfileData, XmpProfileData = XmpProfileData };

    /// <summary>
    /// Returns a copy of this image (pixels included) that carries <paramref name="iccProfile"/> as its ICC profile.
    /// The bytes are copied, so later changes to the caller's buffer do not affect the image. An empty span returns a
    /// copy without a profile. The profile is stored as given: callers should only attach a profile whose color space
    /// matches the pixel format (RGB for <c>Rgb24</c>/<c>Rgba32</c>/<c>Bgr24</c>/<c>Bgra32</c>/<c>Rgb48</c>/<c>Rgba64</c>,
    /// gray for <c>Gray8</c>/<c>Mono1</c>/<c>GrayAlpha16</c>/<c>Gray16</c>; see <see cref="PixelFormatExtensions.IsGrayFamily"/>).
    /// </summary>
    public RasterImage WithIccProfile(ReadOnlySpan<byte> iccProfile) =>
        CopyWithMetadata(iccProfile.IsEmpty ? null : iccProfile.ToArray(), ExifProfileData, XmpProfileData);

    /// <summary>Returns a copy of this image (pixels included) without an ICC profile; the EXIF and XMP profiles are kept.</summary>
    public RasterImage WithoutIccProfile() => CopyWithMetadata(icc: null, ExifProfileData, XmpProfileData);

    /// <summary>
    /// Returns an image sharing this image's pixel buffer that carries <paramref name="iccProfile"/>, taking ownership
    /// of that array (the caller must not change it afterwards); null or empty removes the profile. For codecs that
    /// own a freshly decoded image.
    /// </summary>
    internal RasterImage WithIccProfileSharingBuffer(byte[]? iccProfile) =>
        new(Width, Height, Format, _pixels, DpiX, DpiY)
        {
            IccProfileData = iccProfile is { Length: > 0 } ? iccProfile : null,
            ExifProfileData = ExifProfileData,
            XmpProfileData = XmpProfileData,
        };

    /// <summary>
    /// Returns <paramref name="target"/> carrying this image's ICC profile when the profile is valid there (same color
    /// family), or <paramref name="target"/> itself otherwise. The target's pixel buffer is shared, not copied.
    /// </summary>
    internal RasterImage CarryIccProfileTo(RasterImage target) =>
        IccProfileData is not null && IsSameColorFamily(Format, target.Format)
            ? target.WithIccProfileSharingBuffer(IccProfileData)
            : target;

    /// <summary>
    /// True when both formats belong to the same color family, RGB (<c>Rgb24</c>, <c>Rgba32</c>, <c>Bgr24</c>,
    /// <c>Bgra32</c>, <c>Rgb48</c>, <c>Rgba64</c>) or gray (<c>Gray8</c>, <c>Mono1</c>, <c>GrayAlpha16</c>, <c>Gray16</c>),
    /// so that a color profile valid for one is valid for the other.
    /// </summary>
    internal static bool IsSameColorFamily(PixelFormat a, PixelFormat b) => IsGrayFamily(a) == IsGrayFamily(b);

    private static bool IsGrayFamily(PixelFormat format) => format.IsGrayFamily();

    private byte[] CopyPixels()
    {
        byte[] copy = new byte[Format.CalculateBufferSize(Width, Height)];
        _pixels.AsSpan(0, copy.Length).CopyTo(copy);
        return copy;
    }

    /// <summary>Returns a writable span for a single horizontal scanline.</summary>
    public Span<byte> GetRowSpan(int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return _pixels.AsSpan(y * Stride, Stride);
    }

    /// <summary>Returns a read-only span for a single horizontal scanline.</summary>
    public ReadOnlySpan<byte> GetReadOnlyRowSpan(int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
        return _pixels.AsSpan(y * Stride, Stride);
    }

    /// <summary>Reads a single pixel at (x, y) as an <see cref="RgbaColor"/> regardless of underlying format.</summary>
    /// <remarks>
    /// 16-bit channels are rounded to 8 bits (<c>(v + 128) / 257</c>); use <see cref="GetPixel64"/> to read them at full
    /// precision. Formats without alpha read as opaque.
    /// </remarks>
    public RgbaColor GetPixel(int x, int y)
    {
        ValidateCoordinates(x, y);
        ReadOnlySpan<byte> row = GetReadOnlyRowSpan(y);

        return Format switch
        {
            PixelFormat.Rgba32 => new RgbaColor(row[x * 4], row[(x * 4) + 1], row[(x * 4) + 2], row[(x * 4) + 3]),
            PixelFormat.Rgb24 => new RgbaColor(row[x * 3], row[(x * 3) + 1], row[(x * 3) + 2], 255),
            PixelFormat.Gray8 => new RgbaColor(row[x], row[x], row[x], 255),
            PixelFormat.Mono1 => ((row[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? RgbaColor.White : RgbaColor.Black,
            _ => PixelAccess.Read(row, Format, x),
        };
    }

    /// <summary>
    /// Reads a single pixel at (x, y) as a 16-bit <see cref="Rgba64Color"/> regardless of underlying format: 16-bit
    /// formats are read exactly, 8-bit channels are widened exactly (<c>v × 257</c>).
    /// </summary>
    /// <param name="x">The column, from 0 to <see cref="Width"/> − 1.</param>
    /// <param name="y">The row, from 0 to <see cref="Height"/> − 1.</param>
    /// <returns>The pixel's color; formats without alpha read as opaque.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The coordinates are outside the image.</exception>
    public Rgba64Color GetPixel64(int x, int y)
    {
        ValidateCoordinates(x, y);
        return PixelAccess.Read64(GetReadOnlyRowSpan(y), Format, x);
    }

    /// <summary>
    /// Writes a single pixel at (x, y) from a 16-bit <see cref="Rgba64Color"/>: stored exactly in 16-bit formats and
    /// rounded to the nearest 8-bit value (<c>(v + 128) / 257</c>) in 8-bit formats. Gray formats store the BT.601 luma
    /// (<see cref="Rgba64Color.ToGray16"/>), formats without alpha drop it, and <see cref="PixelFormat.Mono1"/> stores
    /// white when the 8-bit gray level is at least 128.
    /// </summary>
    /// <param name="x">The column, from 0 to <see cref="Width"/> − 1.</param>
    /// <param name="y">The row, from 0 to <see cref="Height"/> − 1.</param>
    /// <param name="color">The color.</param>
    /// <exception cref="ArgumentOutOfRangeException">The coordinates are outside the image.</exception>
    public void SetPixel64(int x, int y, Rgba64Color color)
    {
        ValidateCoordinates(x, y);
        PixelAccess.Write64(GetRowSpan(y), Format, x, color);
    }

    /// <summary>Writes a single pixel at (x, y), converting from <see cref="RgbaColor"/> to the image's native format.</summary>
    /// <remarks>16-bit formats store each channel widened exactly (<c>v × 257</c>).</remarks>
    public void SetPixel(int x, int y, RgbaColor color)
    {
        ValidateCoordinates(x, y);
        Span<byte> row = GetRowSpan(y);

        switch (Format)
        {
            case PixelFormat.Rgba32:
            {
                int i = x * 4;
                row[i] = color.R;
                row[i + 1] = color.G;
                row[i + 2] = color.B;
                row[i + 3] = color.A;
                break;
            }
            case PixelFormat.Rgb24:
            {
                int i = x * 3;
                row[i] = color.R;
                row[i + 1] = color.G;
                row[i + 2] = color.B;
                break;
            }
            case PixelFormat.Gray8:
                row[x] = color.ToGray8();
                break;
            default:
                PixelAccess.Write(row, Format, x, color);
                break;
        }
    }

    /// <summary>
    /// Converts this image to the requested <paramref name="targetFormat"/>.
    /// Returns a fresh copy if the format already matches so callers own the returned buffer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The EXIF and XMP profiles are always kept. The ICC profile is kept when the target stays in the same color family
    /// (RGB: <c>Rgba32</c>, <c>Rgb24</c>, <c>Bgra32</c>, <c>Bgr24</c>, <c>Rgb48</c>, <c>Rgba64</c>; gray: <c>Gray8</c>,
    /// <c>Mono1</c>, <c>GrayAlpha16</c>, <c>Gray16</c>) and dropped when the conversion crosses families (RGB ↔ gray),
    /// because an RGB profile cannot describe gray pixels and vice versa. The conversion itself is not color managed.
    /// </para>
    /// <para>
    /// Channel precision converts exactly: 8-bit values widen to 16 bits as <c>v × 257</c> (0 → 0, 255 → 65535) and
    /// 16-bit values narrow to the nearest 8-bit value, <c>(v + 128) / 257</c>, so 8 → 16 → 8 is lossless. BGR formats
    /// swap the channel order. Gray targets store the BT.601 luma (<see cref="RgbaColor.ToGray8"/>, or
    /// <see cref="Rgba64Color.ToGray16"/> when either side is 16-bit). Alpha is kept between formats that have it, is
    /// dropped (not composited) when the target has none, and is opaque when the source has none.
    /// <see cref="PixelFormat.Mono1"/> targets are white where the 8-bit gray level is at least
    /// <paramref name="monoThreshold"/>.
    /// </para>
    /// </remarks>
    public RasterImage ConvertTo(PixelFormat targetFormat, byte monoThreshold = 128)
    {
        if (Format == targetFormat)
        {
            return CopyImageWithZeroPadding(); // Mono1 padding bits are cleared, as for every other conversion
        }

        var result = new RasterImage(Width, Height, targetFormat, DpiX, DpiY)
        {
            IccProfileData = IsSameColorFamily(Format, targetFormat) ? IccProfileData : null,
            ExifProfileData = ExifProfileData,
            XmpProfileData = XmpProfileData,
        };

        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> srcRow = GetReadOnlyRowSpan(y);
            Span<byte> dstRow = result.GetRowSpan(y);
            ConvertScanline(srcRow, Format, dstRow, targetFormat, Width, monoThreshold);
        }

        return result;
    }

    internal static void ConvertScanline(
        ReadOnlySpan<byte> src,
        PixelFormat srcFormat,
        Span<byte> dst,
        PixelFormat dstFormat,
        int width,
        byte monoThreshold)
    {
        // Fast paths for the most common pairs; fallback handles every remaining pair cleanly.
        if (srcFormat == PixelFormat.Rgb24 && dstFormat == PixelFormat.Rgba32)
        {
            for (int x = 0; x < width; x++)
            {
                int s = x * 3;
                int d = x * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = 255;
            }
            return;
        }

        if (srcFormat == PixelFormat.Rgba32 && dstFormat == PixelFormat.Rgb24)
        {
            for (int x = 0; x < width; x++)
            {
                int s = x * 4;
                int d = x * 3;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
            }
            return;
        }

        if (srcFormat == PixelFormat.Gray8 && dstFormat == PixelFormat.Rgba32)
        {
            for (int x = 0; x < width; x++)
            {
                byte g = src[x];
                int d = x * 4;
                dst[d] = g;
                dst[d + 1] = g;
                dst[d + 2] = g;
                dst[d + 3] = 255;
            }
            return;
        }

        if (srcFormat == PixelFormat.Mono1 && dstFormat == PixelFormat.Gray8)
        {
            for (int x = 0; x < width; x++)
            {
                bool isWhite = ((src[x >> 3] >> (7 - (x & 7))) & 1) != 0;
                dst[x] = isWhite ? (byte)255 : (byte)0;
            }
            return;
        }

        if (srcFormat.IsExtended() || dstFormat.IsExtended())
        {
            ConvertExtendedScanline(src, srcFormat, dst, dstFormat, width, monoThreshold);
            return;
        }

        // General path: decode each pixel to RgbaColor, then encode to dstFormat.
        for (int x = 0; x < width; x++)
        {
            RgbaColor pixel = srcFormat switch
            {
                PixelFormat.Rgba32 => new RgbaColor(src[x * 4], src[(x * 4) + 1], src[(x * 4) + 2], src[(x * 4) + 3]),
                PixelFormat.Rgb24 => new RgbaColor(src[x * 3], src[(x * 3) + 1], src[(x * 3) + 2], 255),
                PixelFormat.Gray8 => new RgbaColor(src[x], src[x], src[x], 255),
                PixelFormat.Mono1 => ((src[x >> 3] >> (7 - (x & 7))) & 1) != 0 ? RgbaColor.White : RgbaColor.Black,
                _ => throw new InvalidOperationException($"Unsupported source format: {srcFormat}")
            };

            switch (dstFormat)
            {
                case PixelFormat.Rgba32:
                    dst[x * 4] = pixel.R;
                    dst[(x * 4) + 1] = pixel.G;
                    dst[(x * 4) + 2] = pixel.B;
                    dst[(x * 4) + 3] = pixel.A;
                    break;
                case PixelFormat.Rgb24:
                    dst[x * 3] = pixel.R;
                    dst[(x * 3) + 1] = pixel.G;
                    dst[(x * 3) + 2] = pixel.B;
                    break;
                case PixelFormat.Gray8:
                    dst[x] = pixel.ToGray8();
                    break;
                case PixelFormat.Mono1:
                    if (pixel.ToGray8() >= monoThreshold)
                    {
                        dst[x >> 3] |= (byte)(1 << (7 - (x & 7)));
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported destination format: {dstFormat}");
            }
        }
    }

    /// <summary>
    /// Converts one scanline where either side is one of the formats added after <see cref="PixelFormat.Mono1"/>
    /// (into a zeroed destination). Channel swaps and 8 ↔ 16-bit widening of the same layout have fast paths; the rest
    /// go pixel by pixel through <see cref="Rgba64Color"/> when either side is 16-bit, and <see cref="RgbaColor"/> otherwise.
    /// </summary>
    private static void ConvertExtendedScanline(
        ReadOnlySpan<byte> src, PixelFormat srcFormat, Span<byte> dst, PixelFormat dstFormat, int width, byte monoThreshold)
    {
        switch ((srcFormat, dstFormat))
        {
            case (PixelFormat.Rgba32, PixelFormat.Bgra32):
            case (PixelFormat.Bgra32, PixelFormat.Rgba32):
                for (int i = 0; i < width * 4; i += 4)
                {
                    dst[i] = src[i + 2];
                    dst[i + 1] = src[i + 1];
                    dst[i + 2] = src[i];
                    dst[i + 3] = src[i + 3];
                }

                return;
            case (PixelFormat.Rgb24, PixelFormat.Bgr24):
            case (PixelFormat.Bgr24, PixelFormat.Rgb24):
                for (int i = 0; i < width * 3; i += 3)
                {
                    dst[i] = src[i + 2];
                    dst[i + 1] = src[i + 1];
                    dst[i + 2] = src[i];
                }

                return;
            case (PixelFormat.Rgba32, PixelFormat.Rgba64):
            case (PixelFormat.Rgb24, PixelFormat.Rgb48):
            case (PixelFormat.Gray8, PixelFormat.Gray16):
                for (int i = 0; i < width * dstFormat.GetChannelCount(); i++)
                {
                    PixelAccess.WriteU16(dst, i * 2, Rgba64Color.To16(src[i]));
                }

                return;
            case (PixelFormat.Rgba64, PixelFormat.Rgba32):
            case (PixelFormat.Rgb48, PixelFormat.Rgb24):
            case (PixelFormat.Gray16, PixelFormat.Gray8):
                for (int i = 0; i < width * dstFormat.GetChannelCount(); i++)
                {
                    dst[i] = Rgba64Color.To8(PixelAccess.ReadU16(src, i * 2));
                }

                return;
        }

        if (srcFormat.Is16Bit() || dstFormat.Is16Bit())
        {
            for (int x = 0; x < width; x++)
            {
                PixelAccess.Write64(dst, dstFormat, x, PixelAccess.Read64(src, srcFormat, x), monoThreshold);
            }

            return;
        }

        for (int x = 0; x < width; x++)
        {
            PixelAccess.Write(dst, dstFormat, x, PixelAccess.Read(src, srcFormat, x), monoThreshold);
        }
    }

    /// <summary>
    /// Returns this image rotated clockwise by <paramref name="angle"/>. The rotation is exact and lossless, and the
    /// result always has a newly allocated pixel buffer (also for <see cref="RotationAngle.None"/>), so callers own it.
    /// </summary>
    /// <remarks>
    /// The pixel format and the ICC, EXIF and XMP profiles are kept, except that for a rotation other than
    /// <see cref="RotationAngle.None"/> an EXIF <c>Orientation</c> other than <see cref="ExifOrientation.TopLeft"/> is reset
    /// to it and any <c>tiff:Orientation</c> property is removed from the XMP packet: the stored pixels are physically reoriented, so a viewer must not apply the old orientation on top (call
    /// <see cref="AutoOrient"/> first to rotate the image as it is displayed). For <see cref="RotationAngle.Clockwise90"/> and
    /// <see cref="RotationAngle.Clockwise270"/> the width and height swap, and so do <see cref="DpiX"/> and
    /// <see cref="DpiY"/>, so the physical size in points is rotated too. A pixel at (x, y) moves to
    /// (<c>Height - 1 - y</c>, x) for 90°, (<c>Width - 1 - x</c>, <c>Height - 1 - y</c>) for 180° and
    /// (y, <c>Width - 1 - x</c>) for 270°. For <see cref="PixelFormat.Mono1"/>, the padding bits at the end of each
    /// row of the result are zero.
    /// </remarks>
    /// <param name="angle">The clockwise rotation.</param>
    /// <returns>The rotated image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="angle"/> is not a defined <see cref="RotationAngle"/>.</exception>
    public RasterImage Rotate(RotationAngle angle)
    {
        RotationAngleHelpers.ThrowIfUndefined(angle);

        bool swap = angle.SwapsAxes();
        var result = new RasterImage(
            swap ? Height : Width,
            swap ? Width : Height,
            Format,
            swap ? DpiY : DpiX,
            swap ? DpiX : DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = angle == RotationAngle.None ? ExifProfileData : ReorientedExifProfile(),
            XmpProfileData = angle == RotationAngle.None ? XmpProfileData : ReorientedXmpProfile(),
        };

        if (angle is RotationAngle.Clockwise90 or RotationAngle.Clockwise270)
        {
            // 90°: destination row dy is source column dy read bottom-up; 270°: column Width - 1 - dy read top-down.
            bool clockwise90 = angle == RotationAngle.Clockwise90;
            GatherColumns(result, fromRight: !clockwise90, bottomUp: clockwise90);
        }
        else if (Format == PixelFormat.Mono1)
        {
            RotateMono1(angle, result);
        }
        else
        {
            RotateBytes(angle, result, Format.GetBitsPerPixel() / 8);
        }

        return result;
    }

    /// <summary>
    /// Rotates a whole-byte-per-pixel image by <see cref="RotationAngle.None"/> or <see cref="RotationAngle.Clockwise180"/>
    /// into <paramref name="result"/> (quarter turns go through <see cref="GatherColumns"/>).
    /// </summary>
    private void RotateBytes(RotationAngle angle, RasterImage result, int bytesPerPixel)
    {
        ReadOnlySpan<byte> src = _pixels.AsSpan(0, Format.CalculateBufferSize(Width, Height));
        if (angle == RotationAngle.None)
        {
            src.CopyTo(result._pixels);
            return;
        }

        for (int dy = 0; dy < result.Height; dy++)
        {
            // Each destination row is a source row read right-to-left.
            Span<byte> dstRow = result._pixels.AsSpan(dy * result.Stride, result.Stride);
            CopyRun(src, ((Height - 1 - dy) * Stride) + ((Width - 1) * bytesPerPixel), -bytesPerPixel, dstRow, bytesPerPixel);
        }
    }

    /// <summary>
    /// Fills <paramref name="result"/>, of this image's size with width and height swapped, so that each destination
    /// row dy is one source column: column dy, or column <c>Width - 1 - dy</c> when <paramref name="fromRight"/> is set,
    /// read top-down, or bottom-up when <paramref name="bottomUp"/> is set. This is a 90° rotation (left, bottom-up), a
    /// 270° rotation (right, top-down), a transpose (left, top-down) or a transverse (right, bottom-up), in one pass.
    /// For <see cref="PixelFormat.Mono1"/> the padding bits at the end of each destination row are zero.
    /// </summary>
    private void GatherColumns(RasterImage result, bool fromRight, bool bottomUp)
    {
        ReadOnlySpan<byte> src = _pixels;
        int firstRow = bottomUp ? (Height - 1) * Stride : 0;
        int step = bottomUp ? -Stride : Stride;
        int dstWidth = result.Width;
        int dstStride = result.Stride;

        if (Format == PixelFormat.Mono1)
        {
            // The source bit position is fixed per destination row; gather 8 bits at a time into whole destination bytes.
            for (int dy = 0; dy < result.Height; dy++)
            {
                int sx = fromRight ? Width - 1 - dy : dy;
                int s = firstRow + (sx >> 3);
                int shift = 7 - (sx & 7);
                Span<byte> dstRow = result._pixels.AsSpan(dy * dstStride, dstStride);

                int dx = 0;
                for (int d = 0; d < dstStride; d++)
                {
                    int count = Math.Min(8, dstWidth - dx);
                    int packed = 0;
                    for (int bit = 0; bit < count; bit++, s += step)
                    {
                        packed |= ((src[s] >> shift) & 1) << (7 - bit);
                    }

                    dstRow[d] = (byte)packed;
                    dx += count;
                }
            }

            return;
        }

        int bytesPerPixel = Format.GetBitsPerPixel() / 8;
        for (int dy = 0; dy < result.Height; dy++)
        {
            int sx = fromRight ? Width - 1 - dy : dy;
            CopyRun(src, firstRow + (sx * bytesPerPixel), step, result._pixels.AsSpan(dy * dstStride, dstStride), bytesPerPixel);
        }
    }

    /// <summary>
    /// Fills <paramref name="dstRow"/> (whole pixels only) from a straight run through <paramref name="src"/> that starts
    /// at byte <paramref name="start"/> and advances <paramref name="step"/> bytes per pixel.
    /// </summary>
    private static void CopyRun(ReadOnlySpan<byte> src, int start, int step, Span<byte> dstRow, int bytesPerPixel)
    {
        int s = start;
        int dstWidth = dstRow.Length / bytesPerPixel;
        switch (bytesPerPixel)
        {
            case 1:
                for (int dx = 0; dx < dstWidth; dx++, s += step)
                {
                    dstRow[dx] = src[s];
                }
                break;
            case 3:
                for (int d = 0; d < dstRow.Length; d += 3, s += step)
                {
                    dstRow[d] = src[s];
                    dstRow[d + 1] = src[s + 1];
                    dstRow[d + 2] = src[s + 2];
                }
                break;
            case 4:
                for (int d = 0; d < dstRow.Length; d += 4, s += step)
                {
                    dstRow[d] = src[s];
                    dstRow[d + 1] = src[s + 1];
                    dstRow[d + 2] = src[s + 2];
                    dstRow[d + 3] = src[s + 3];
                }
                break;
            default:
                for (int d = 0; d < dstRow.Length; d += bytesPerPixel, s += step)
                {
                    src.Slice(s, bytesPerPixel).CopyTo(dstRow.Slice(d, bytesPerPixel));
                }
                break;
        }
    }

    /// <summary>
    /// Rotates a <see cref="PixelFormat.Mono1"/> image by <see cref="RotationAngle.None"/> or
    /// <see cref="RotationAngle.Clockwise180"/> into <paramref name="result"/> (quarter turns go through <see cref="GatherColumns"/>).
    /// </summary>
    private void RotateMono1(RotationAngle angle, RasterImage result)
    {
        ReadOnlySpan<byte> src = _pixels;
        Span<byte> dst = result._pixels;
        int padBits = (Stride * 8) - Width;
        byte lastByteMask = (byte)(0xFF << padBits);

        if (angle == RotationAngle.None)
        {
            src[..dst.Length].CopyTo(dst);
            if (padBits != 0)
            {
                for (int y = 0; y < Height; y++)
                {
                    dst[((y + 1) * Stride) - 1] &= lastByteMask;
                }
            }
            return;
        }

        for (int dy = 0; dy < Height; dy++)
        {
            MirrorMono1Row(src.Slice((Height - 1 - dy) * Stride, Stride), dst.Slice(dy * Stride, Stride), padBits);
        }
    }

    /// <summary>Reverses the bit order of a byte (bit 7 becomes bit 0).</summary>
    private static int ReverseBits(byte value)
    {
        int v = value;
        v = ((v & 0xF0) >> 4) | ((v & 0x0F) << 4);
        v = ((v & 0xCC) >> 2) | ((v & 0x33) << 2);
        v = ((v & 0xAA) >> 1) | ((v & 0x55) << 1);
        return v;
    }

    private void ValidateCoordinates(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Width);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);
    }
}
