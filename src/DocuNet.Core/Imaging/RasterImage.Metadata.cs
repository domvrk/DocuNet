using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace DocuNet.Core.Imaging;

/// <content>
/// Embedded EXIF and XMP metadata, EXIF orientation, <see cref="Flip(FlipMode)"/> and <see cref="AutoOrient"/>.
/// </content>
public sealed partial class RasterImage
{
    /// <summary>The raw EXIF profile (a TIFF structure), never mutated once assigned (so instances may share it), or null.</summary>
    private byte[]? ExifProfileData { get; init; }

    /// <summary>The raw XMP packet, never mutated once assigned (so instances may share it), or null.</summary>
    private byte[]? XmpProfileData { get; init; }

    /// <summary>True when the image carries an embedded EXIF profile.</summary>
    public bool HasExifProfile => ExifProfileData is not null;

    /// <summary>
    /// The raw bytes of the embedded EXIF profile, or an empty span when there is none. They form a TIFF structure
    /// (<c>II</c>/<c>MM</c> byte-order mark, 42, IFD0 offset, IFD0, ...) without the 6-byte <c>"Exif\0\0"</c>
    /// identifier of a JPEG <c>APP1</c> segment, as in a PNG <c>eXIf</c> chunk. The profile is opaque apart from its
    /// <c>Orientation</c> tag (see <see cref="Orientation"/> and <see cref="ExifMetadata"/>): codecs preserve it.
    /// </summary>
    public ReadOnlySpan<byte> ExifProfile => ExifProfileData;

    /// <summary>Returns a copy of the embedded EXIF profile bytes, or null when the image has none.</summary>
    public byte[]? GetExifProfileBytes() => ExifProfileData is { } exif ? (byte[])exif.Clone() : null;

    /// <summary>True when the image carries an embedded XMP packet.</summary>
    public bool HasXmpProfile => XmpProfileData is not null;

    /// <summary>
    /// The raw bytes of the embedded XMP packet (UTF-8 XML, typically <c>&lt;?xpacket begin=...?&gt;</c> ...
    /// <c>&lt;?xpacket end=...?&gt;</c>), or an empty span when there is none. Opaque at this level: codecs preserve it.
    /// </summary>
    public ReadOnlySpan<byte> XmpProfile => XmpProfileData;

    /// <summary>Returns a copy of the embedded XMP packet bytes, or null when the image has none.</summary>
    public byte[]? GetXmpProfileBytes() => XmpProfileData is { } xmp ? (byte[])xmp.Clone() : null;

    /// <summary>
    /// The orientation stated by the <c>Orientation</c> tag of the EXIF profile (for a TIFF, its own <c>Orientation</c>
    /// tag, which the decoder exposes as a minimal EXIF profile), or null when there is no profile, no such tag, or the
    /// profile is malformed or holds a value other than 1 to 8. Parsed on each access; never throws.
    /// </summary>
    public ExifOrientation? Orientation =>
        ExifProfileData is { } exif && ExifMetadata.TryGetOrientation(exif, out ExifOrientation orientation) ? orientation : null;

    /// <summary>
    /// Returns a copy of this image (pixels included) that carries <paramref name="exif"/> as its EXIF profile. The
    /// bytes are copied; a leading JPEG <c>"Exif\0\0"</c> identifier is dropped, so the stored profile starts with its
    /// TIFF header. An empty span returns a copy without an EXIF profile. Nothing else (pixels, resolution, ICC and XMP
    /// profiles) changes, so a profile whose <c>Orientation</c> is not <see cref="ExifOrientation.TopLeft"/> makes
    /// <see cref="Orientation"/> report it.
    /// </summary>
    /// <param name="exif">The raw EXIF profile.</param>
    /// <returns>The copy carrying the profile.</returns>
    /// <remarks>
    /// Preferred over <see cref="WithExifProfile(Imaging.ExifProfile)"/> for ambiguous arguments such as
    /// <c>default</c> or <c>null</c>, which therefore remove the EXIF profile.
    /// </remarks>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    public RasterImage WithExifProfile(ReadOnlySpan<byte> exif)
    {
        ReadOnlySpan<byte> tiff = ExifMetadata.SkipJpegIdentifier(exif);
        return CopyWithMetadata(IccProfileData, tiff.IsEmpty ? null : tiff.ToArray(), XmpProfileData);
    }

    /// <summary>
    /// Returns a copy of this image (pixels included) carrying <paramref name="profile"/> serialized as its EXIF profile.
    /// </summary>
    /// <param name="profile">The typed EXIF profile.</param>
    /// <returns>The copy carrying the serialized EXIF profile.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public RasterImage WithExifProfile(ExifProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return CopyWithMetadata(IccProfileData, profile.ToByteArray(), XmpProfileData);
    }

    /// <summary>
    /// Parses this image's embedded EXIF bytes into a typed <see cref="ExifProfile"/>. Returns false when the image has
    /// no EXIF profile or its header/IFD0 is malformed.
    /// </summary>
    public bool TryGetExifProfile(out ExifProfile? profile) => Imaging.ExifProfile.TryParse(ExifProfile, out profile);

    /// <summary>Returns a copy of this image (pixels included) without an EXIF profile.</summary>
    public RasterImage WithoutExifProfile() => CopyWithMetadata(IccProfileData, exif: null, XmpProfileData);

    /// <summary>
    /// Returns a copy of this image (pixels included) that carries <paramref name="xmp"/> as its XMP packet. The bytes
    /// are copied and stored as given; an empty span returns a copy without an XMP packet.
    /// </summary>
    /// <param name="xmp">The raw XMP packet.</param>
    /// <returns>The copy carrying the packet.</returns>
    public RasterImage WithXmpProfile(ReadOnlySpan<byte> xmp) =>
        CopyWithMetadata(IccProfileData, ExifProfileData, xmp.IsEmpty ? null : xmp.ToArray());

    /// <summary>Returns a copy of this image (pixels included) without an XMP packet.</summary>
    public RasterImage WithoutXmpProfile() => CopyWithMetadata(IccProfileData, ExifProfileData, xmp: null);

    /// <summary>
    /// Returns a copy of this image (pixels included) whose EXIF <c>Orientation</c> tag is <paramref name="orientation"/>,
    /// without touching any pixel. The existing EXIF profile is edited (see <see cref="ExifMetadata.WithOrientation"/>);
    /// without one, a minimal profile holding only the orientation is created.
    /// </summary>
    /// <param name="orientation">The orientation to record.</param>
    /// <returns>The copy with the new orientation.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="orientation"/> is not a value from 1 to 8.</exception>
    public RasterImage WithOrientation(ExifOrientation orientation)
    {
        ExifOrientationHelpers.ThrowIfUndefined(orientation);
        byte[] exif = ExifProfileData is { } existing
            ? ExifMetadata.WithOrientation(existing, orientation)
            : ExifMetadata.Create(orientation);
        return CopyWithMetadata(IccProfileData, exif, XmpProfileData);
    }

    /// <summary>
    /// Returns this image mirrored along <paramref name="mode"/>. The flip is exact and lossless, and the result always has
    /// a newly allocated pixel buffer, so callers own it.
    /// </summary>
    /// <remarks>
    /// The size, pixel format, resolution and the ICC, EXIF and XMP profiles are kept, except that an EXIF
    /// <c>Orientation</c> other than <see cref="ExifOrientation.TopLeft"/> is reset to it and any <c>tiff:Orientation</c>
    /// property is removed from the XMP packet: the pixels are physically reoriented, so a viewer must not apply the old
    /// orientation on top. For <see cref="PixelFormat.Mono1"/>, any width
    /// works (not just multiples of 8), and the padding bits at the end of each row of the result are zero.
    /// </remarks>
    /// <param name="mode">The mirror axis.</param>
    /// <returns>The flipped image.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="FlipMode"/>.</exception>
    public RasterImage Flip(FlipMode mode)
    {
        FlipModeHelpers.ThrowIfUndefined(mode);

        var result = new RasterImage(Width, Height, Format, DpiX, DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = ReorientedExifProfile(),
            XmpProfileData = ReorientedXmpProfile(),
        };

        Span<byte> dst = result._pixels;
        if (mode == FlipMode.Vertical)
        {
            for (int y = 0; y < Height; y++)
            {
                _pixels.AsSpan((Height - 1 - y) * Stride, Stride).CopyTo(dst.Slice(y * Stride, Stride));
            }

            ZeroMono1Padding(result);
            return result;
        }

        if (Format == PixelFormat.Mono1)
        {
            int padBits = (Stride * 8) - Width;
            for (int y = 0; y < Height; y++)
            {
                MirrorMono1Row(_pixels.AsSpan(y * Stride, Stride), dst.Slice(y * Stride, Stride), padBits);
            }

            return result;
        }

        int bytesPerPixel = Format.GetBitsPerPixel() / 8;
        for (int y = 0; y < Height; y++)
        {
            ReadOnlySpan<byte> srcRow = _pixels.AsSpan(y * Stride, Stride);
            Span<byte> dstRow = dst.Slice(y * Stride, Stride);
            MirrorByteRow(srcRow, dstRow, bytesPerPixel, Width);
        }

        return result;
    }

    /// <summary>
    /// Mirrors this image's pixels in place and returns a wrapper sharing the same pixel buffer with reoriented EXIF/XMP
    /// metadata (for <see cref="RasterImageMutator"/>, which owns the working copy).
    /// </summary>
    internal RasterImage FlipInPlace(FlipMode mode)
    {
        FlipModeHelpers.ThrowIfUndefined(mode);

        if (mode == FlipMode.Vertical)
        {
            byte[] temp = ArrayPool<byte>.Shared.Rent(Stride);
            try
            {
                Span<byte> scratch = temp.AsSpan(0, Stride);
                int half = Height / 2;
                for (int y = 0; y < half; y++)
                {
                    Span<byte> top = _pixels.AsSpan(y * Stride, Stride);
                    Span<byte> bottom = _pixels.AsSpan((Height - 1 - y) * Stride, Stride);
                    top.CopyTo(scratch);
                    bottom.CopyTo(top);
                    scratch.CopyTo(bottom);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }

            ZeroMono1Padding(this);
        }
        else if (Format == PixelFormat.Mono1)
        {
            int padBits = (Stride * 8) - Width;
            byte[] temp = ArrayPool<byte>.Shared.Rent(Stride);
            try
            {
                Span<byte> scratch = temp.AsSpan(0, Stride);
                for (int y = 0; y < Height; y++)
                {
                    Span<byte> row = _pixels.AsSpan(y * Stride, Stride);
                    MirrorMono1Row(row, scratch, padBits);
                    scratch.CopyTo(row);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(temp);
            }
        }
        else
        {
            int bpp = Format.GetBitsPerPixel() / 8;
            int half = Width / 2;
            ParallelRows.ForRange(Width, Height, (startY, endY) =>
            {
                Span<byte> pixel = stackalloc byte[8];
                Span<byte> scratch = pixel[..bpp];
                for (int y = startY; y < endY; y++)
                {
                    Span<byte> row = _pixels.AsSpan(y * Stride, Stride);
                    for (int x = 0; x < half; x++)
                    {
                        Span<byte> left = row.Slice(x * bpp, bpp);
                        Span<byte> right = row.Slice((Width - 1 - x) * bpp, bpp);
                        left.CopyTo(scratch);
                        right.CopyTo(left);
                        scratch.CopyTo(right);
                    }
                }
            });
        }

        byte[]? reorientedExif = ReorientedExifProfile();
        byte[]? reorientedXmp = ReorientedXmpProfile();
        if (ReferenceEquals(reorientedExif, ExifProfileData) && ReferenceEquals(reorientedXmp, XmpProfileData))
        {
            return this;
        }

        return new RasterImage(Width, Height, Format, _pixels, DpiX, DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = reorientedExif,
            XmpProfileData = reorientedXmp,
        };
    }

    /// <summary>
    /// Returns this image with its pixels stored upright according to <see cref="Orientation"/>, as a viewer would
    /// display it, and the EXIF <c>Orientation</c> reset to <see cref="ExifOrientation.TopLeft"/> (and any
    /// <c>tiff:Orientation</c> property removed from the XMP packet) so that re-encoding never rotates it twice. The
    /// result always has a newly allocated pixel buffer, and only one: every orientation is applied in a single pass.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transform for each orientation is: 1 none; 2 <see cref="FlipMode.Horizontal"/>; 3 a 180° rotation;
    /// 4 <see cref="FlipMode.Vertical"/>; 5 a 90° clockwise rotation, then <see cref="FlipMode.Horizontal"/> (a transpose);
    /// 6 a 90° clockwise rotation; 7 a 270° clockwise rotation, then <see cref="FlipMode.Horizontal"/> (a transverse);
    /// 8 a 270° clockwise rotation. For 5 to 8 the width and height swap, and so do <see cref="DpiX"/> and <see cref="DpiY"/>.
    /// </para>
    /// <para>
    /// Without an EXIF profile, or with no valid orientation or orientation 1, this returns an unchanged copy (as
    /// <see cref="Rotate(RotationAngle)"/> with <see cref="RotationAngle.None"/>: the padding bits at the end of each
    /// <see cref="PixelFormat.Mono1"/> row are zero, and the XMP packet is kept as it is). The pixel format and the ICC,
    /// EXIF and XMP profiles are kept, apart from the orientation edits above.
    /// </para>
    /// </remarks>
    /// <returns>The upright image.</returns>
    public RasterImage AutoOrient() => (Orientation ?? ExifOrientation.TopLeft) switch
    {
        ExifOrientation.TopRight => Flip(FlipMode.Horizontal),
        ExifOrientation.BottomRight => Rotate(RotationAngle.Clockwise180),
        ExifOrientation.BottomLeft => Flip(FlipMode.Vertical),
        ExifOrientation.LeftTop => Transpose(transverse: false),
        ExifOrientation.RightTop => Rotate(RotationAngle.Clockwise90),
        ExifOrientation.RightBottom => Transpose(transverse: true),
        ExifOrientation.LeftBottom => Rotate(RotationAngle.Clockwise270),
        _ => Rotate(RotationAngle.None),
    };

    /// <summary>
    /// Mirrors the image across its main diagonal, (x, y) to (y, x) (a transpose: EXIF orientation 5), or with
    /// <paramref name="transverse"/> across its anti-diagonal, (x, y) to (<c>Height - 1 - y</c>, <c>Width - 1 - x</c>)
    /// (EXIF orientation 7), in one pass into one new buffer. Width and height swap, and so do <see cref="DpiX"/> and
    /// <see cref="DpiY"/>; the orientation metadata is reset as by <see cref="Rotate(RotationAngle)"/>.
    /// </summary>
    private RasterImage Transpose(bool transverse)
    {
        var result = new RasterImage(Height, Width, Format, DpiY, DpiX)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = ReorientedExifProfile(),
            XmpProfileData = ReorientedXmpProfile(),
        };

        // Destination row dy is source column dy read top-down (transpose), or column Width - 1 - dy read bottom-up.
        GatherColumns(result, fromRight: transverse, bottomUp: transverse);
        return result;
    }

    /// <summary>
    /// Returns an image sharing this image's pixel buffer (and ICC profile) that carries <paramref name="exif"/> and
    /// <paramref name="xmp"/>, taking ownership of those arrays (the caller must not change them afterwards); null or
    /// empty removes a profile. For codecs that own a freshly decoded image.
    /// </summary>
    internal RasterImage WithMetadataSharingBuffer(byte[]? exif, byte[]? xmp)
    {
        byte[]? exifData = exif is { Length: > 0 } ? exif : null;
        byte[]? xmpData = xmp is { Length: > 0 } ? xmp : null;
        if (exifData is null && xmpData is null && ExifProfileData is null && XmpProfileData is null)
        {
            return this;
        }

        return new(Width, Height, Format, _pixels, DpiX, DpiY)
        {
            IccProfileData = IccProfileData,
            ExifProfileData = exifData,
            XmpProfileData = xmpData,
        };
    }

    /// <summary>
    /// Returns this image, or one sharing its pixel buffer, whose EXIF orientation is reset to
    /// <see cref="ExifOrientation.TopLeft"/> as after a reorienting transform; for lazy pages whose pending rotations
    /// cancel out, so no pixel transform runs but the orientation must still be reset.
    /// </summary>
    internal RasterImage WithReorientedMetadataSharingBuffer()
    {
        byte[]? exif = ReorientedExifProfile();
        byte[]? xmp = ReorientedXmpProfile();
        return ReferenceEquals(exif, ExifProfileData) && ReferenceEquals(xmp, XmpProfileData)
            ? this
            : WithMetadataSharingBuffer(exif, xmp);
    }

    /// <summary>A copy of the pixels with the given profiles (shared, not copied: callers pass arrays they own or immutable ones).</summary>
    private RasterImage CopyWithMetadata(byte[]? icc, byte[]? exif, byte[]? xmp) =>
        new(Width, Height, Format, CopyPixels(), DpiX, DpiY) { IccProfileData = icc, ExifProfileData = exif, XmpProfileData = xmp };

    /// <summary>The EXIF profile for a result whose pixels were reoriented: its orientation reset to 1 (or null without a profile).</summary>
    private byte[]? ReorientedExifProfile() => ExifProfileData is { } exif ? ExifMetadata.NormalizeOrientation(exif) : null;

    /// <summary>
    /// The XMP packet for a result whose pixels were reoriented: without its <c>tiff:Orientation</c> properties (the same
    /// array when it has none), or null without a packet.
    /// </summary>
    private byte[]? ReorientedXmpProfile() => XmpProfileData is { } xmp ? XmpMetadata.RemoveOrientation(xmp) : null;

    /// <summary>Mirrors one row of whole-byte pixels.</summary>
    private static void MirrorByteRow(ReadOnlySpan<byte> src, Span<byte> dst, int bytesPerPixel, int width)
    {
        switch (bytesPerPixel)
        {
            case 1:
                src[..width].CopyTo(dst);
                dst[..width].Reverse();
                break;
            case 2:
                src.CopyTo(dst);
                MemoryMarshal.Cast<byte, ushort>(dst).Reverse();
                break;
            case 3:
                MirrorRow24(src, dst);
                break;
            case 4:
                src.CopyTo(dst);
                MemoryMarshal.Cast<byte, uint>(dst).Reverse();
                break;
            case 8:
                src.CopyTo(dst);
                MemoryMarshal.Cast<byte, ulong>(dst).Reverse();
                break;
            default:
                for (int x = 0, s = (width - 1) * bytesPerPixel; x < width; x++, s -= bytesPerPixel)
                {
                    src.Slice(s, bytesPerPixel).CopyTo(dst.Slice(x * bytesPerPixel, bytesPerPixel));
                }

                break;
        }
    }

    /// <summary>Mirrors one row of 3-byte pixels, 5 pixels at a time from vectors of 16 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MirrorRow24(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int d = 0;
        int end = src.Length;
        if (Vector128.IsHardwareAccelerated)
        {
            // The first byte of each vector belongs to the pixel before; the next store overwrites the zero it leaves.
            Vector128<byte> indices = Vector128.Create((byte)13, 14, 15, 10, 11, 12, 7, 8, 9, 4, 5, 6, 1, 2, 3, 0xFF);
            for (; end >= 16; end -= 15, d += 15)
            {
                Vector128.Shuffle(Vector128.Create(src.Slice(end - 16, 16)), indices).CopyTo(dst.Slice(d, 16));
            }
        }

        for (; end > 0; end -= 3, d += 3)
        {
            dst[d] = src[end - 3];
            dst[d + 1] = src[end - 2];
            dst[d + 2] = src[end - 1];
        }
    }

    /// <summary>
    /// Mirrors one <see cref="PixelFormat.Mono1"/> row: reversing its bytes and the bits within each byte puts the source
    /// padding bits first, so the reversed row is then shifted left by the padding width (shifting zeros in at the end).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MirrorMono1Row(ReadOnlySpan<byte> srcRow, Span<byte> dstRow, int padBits)
    {
        int stride = srcRow.Length;
        int i = 0;
        for (; i + 8 < stride; i += 8)
        {
            // Read little-endian and written big-endian, 8 bytes at a time come out in reverse order.
            ulong current = ReverseBits(BinaryPrimitives.ReadUInt64LittleEndian(srcRow[(stride - 8 - i)..]));
            ulong next = ReverseBits(srcRow[stride - 9 - i]);
            BinaryPrimitives.WriteUInt64BigEndian(dstRow[i..], (current << padBits) | (next >> (8 - padBits)));
        }

        for (; i < stride; i++)
        {
            ulong current = ReverseBits(srcRow[stride - 1 - i]);
            ulong next = i + 1 < stride ? ReverseBits(srcRow[stride - 2 - i]) : 0;
            dstRow[i] = (byte)((current << padBits) | (next >> (8 - padBits)));
        }
    }

    /// <summary>Clears the padding bits at the end of each row of a <see cref="PixelFormat.Mono1"/> image (no-op otherwise).</summary>
    private static void ZeroMono1Padding(RasterImage image)
    {
        int padBits = (image.Stride * 8) - image.Width;
        if (image.Format != PixelFormat.Mono1 || padBits == 0)
        {
            return;
        }

        byte lastByteMask = (byte)(0xFF << padBits);
        for (int y = 0; y < image.Height; y++)
        {
            image._pixels[((y + 1) * image.Stride) - 1] &= lastByteMask;
        }
    }
}
