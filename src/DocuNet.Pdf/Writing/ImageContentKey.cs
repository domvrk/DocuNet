using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DocuNet.Core.Imaging;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// Identifies the image XObject that a <see cref="RasterImage"/> is stored as: everything that changes the stored bytes,
/// and nothing else, so equal keys can share one object. Only keys of the same <see cref="ImageContentHasher"/> may be
/// compared.
/// </summary>
/// <param name="Options">How the image is compressed.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Format">The pixel format of the source.</param>
/// <param name="Pixels">The hash of the pixels, alpha included.</param>
/// <param name="IccProfile">The hash of the ICC profile, or zero without one.</param>
/// <param name="Metadata">What the header of a JPEG-compressed image also stores; default for lossless compression.</param>
internal readonly record struct ImageContentKey(
    PdfImageEncodingOptions Options,
    int Width,
    int Height,
    PixelFormat Format,
    ImageDigest Pixels,
    ImageDigest IccProfile,
    JpegMetadataKey Metadata);

/// <summary>The resolution and the EXIF and XMP profiles (as hashes, zero without one) that a JPEG file carries.</summary>
internal readonly record struct JpegMetadataKey(double DpiX, double DpiY, ImageDigest ExifProfile, ImageDigest XmpProfile);

/// <summary>A whole SHA-256 digest, compared by value without an array.</summary>
internal readonly record struct ImageDigest(UInt128 First, UInt128 Second);

/// <summary>Computes <see cref="ImageContentKey"/>s for the images of one document.</summary>
/// <remarks>
/// A collision would show the wrong image, and the pixels may be chosen by an attacker, so the hash is SHA-256, kept in
/// full: a shortened digest without a secret key would make collisions easier to compute.
/// </remarks>
/// <param name="canHash">
/// Whether SHA-256 may be used. Without it every key is different, so every image is stored on its own.
/// </param>
internal sealed class ImageContentHasher(bool canHash)
{
    private long _count;

    public ImageContentHasher()
        : this(IsHashAvailable)
    {
    }

    /// <summary>Whether SHA-256 can be computed on this machine.</summary>
    /// <remarks>
    /// On Linux and FreeBSD, .NET leaves cryptography to OpenSSL, and hashing ends the process when it is missing. Saving
    /// an image must not need OpenSSL. SHA-256 has no property that tells; <see cref="AesCcm.IsSupported"/> does, without
    /// ending the process. It is only asked, never used to encrypt anything.
    /// </remarks>
    private static bool IsHashAvailable { get; } =
        !(OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD()) || AesCcm.IsSupported;

    /// <summary>The key of <paramref name="image"/> as it is now, stored with <paramref name="options"/>.</summary>
    /// <remarks>
    /// Bytes of the buffer that belong to no pixel (past the last row, or <c>Mono1</c> row padding) do not count. An EXIF
    /// orientation is not applied: turn the image first where it is to be stored upright.
    /// </remarks>
    public ImageContentKey GetKey(RasterImage image, PdfImageEncodingOptions options)
    {
        // Converting to the same format copies the rows with zeroed padding bits.
        RasterImage pixels = image.Format == PixelFormat.Mono1 && image.Width % 8 != 0 ? image.ConvertTo(PixelFormat.Mono1) : image;
        JpegMetadataKey metadata = options.Compression == PdfImageCompression.Jpeg
            ? new JpegMetadataKey(image.DpiX, image.DpiY, HashProfile(image.ExifProfile), HashProfile(image.XmpProfile))
            : default;
        return new ImageContentKey(
            options,
            image.Width,
            image.Height,
            image.Format,
            Hash(pixels.ReadOnlyData[..(pixels.Stride * pixels.Height)]),
            HashProfile(image.IccProfile),
            metadata);
    }

    private ImageDigest HashProfile(ReadOnlySpan<byte> profile) => profile.IsEmpty ? default : Hash(profile);

    private ImageDigest Hash(ReadOnlySpan<byte> data)
    {
        if (!canHash)
        {
            return new ImageDigest(UInt128.Zero, (UInt128)Interlocked.Increment(ref _count)); // equal to no other key of this instance
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, digest);
        return MemoryMarshal.Read<ImageDigest>(digest);
    }
}
