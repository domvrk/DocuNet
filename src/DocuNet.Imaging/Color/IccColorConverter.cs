using DocuNet.Core.Imaging;

namespace DocuNet.Imaging.Color;

/// <summary>
/// Converts images that carry an embedded ICC profile to sRGB, in pure managed code, for Matrix/TRC RGB profiles
/// (<c>Rgb24</c>, <c>Rgba32</c>) and gray TRC profiles (<c>Gray8</c>).
/// </summary>
/// <remarks>
/// <para>
/// Conversion is relative colorimetric: device values go through the profile's tone curves and colorant matrix to the
/// D50 profile connection space, are adapted to D65 with the Bradford transform, and are then encoded as sRGB. The
/// alpha channel of <c>Rgba32</c> images is copied unchanged, and the converted image keeps the source's EXIF and XMP
/// profiles: only the ICC profile, which no longer describes the pixels, is dropped.
/// </para>
/// <para>
/// Nothing here throws on bad profile data: an image without a profile, with a malformed profile, with a profile that
/// does not match its pixel format, or with a profile that is not Matrix/TRC (e.g. lookup-table-only <c>A2B0</c>
/// profiles, or CMYK) is returned unchanged. <see cref="TryConvertToSrgb"/> reports whether a conversion happened.
/// </para>
/// </remarks>
public static class IccColorConverter
{
    /// <summary>
    /// Returns <paramref name="source"/> converted to sRGB: a new image without an ICC profile (EXIF and XMP are kept) when the profile is a
    /// supported Matrix/TRC or gray TRC profile; otherwise <paramref name="source"/> itself (unchanged, keeping any
    /// profile it has). An image without a profile is already sRGB by convention and is returned as is.
    /// </summary>
    public static RasterImage ConvertToSrgb(RasterImage source)
    {
        TryConvertToSrgb(source, out RasterImage converted);
        return converted;
    }

    /// <summary>
    /// Converts <paramref name="source"/> to sRGB when its ICC profile is supported (see <see cref="ConvertToSrgb"/>).
    /// </summary>
    /// <param name="source">The image to convert.</param>
    /// <param name="converted">
    /// The converted image (new, without an ICC profile) when the method returns true; <paramref name="source"/> itself
    /// otherwise.
    /// </param>
    /// <returns>True when the pixels were converted; false when there was no profile or it could not be applied.</returns>
    public static bool TryConvertToSrgb(RasterImage source, out RasterImage converted)
    {
        ArgumentNullException.ThrowIfNull(source);
        converted = source;
        if (!source.HasIccProfile || source.Format == PixelFormat.Mono1
            || !IccProfile.TryParse(source.IccProfile, out IccProfile? profile)
            || !profile.MatchesPixelFormat(source.Format)
            || IccTransform.TryCreate(profile) is not { } transform)
        {
            return false;
        }

        converted = transform.Apply(source);
        return true;
    }

    /// <summary>
    /// Attaches the ICC profile of a decoder's <em>source</em> samples to the freshly decoded (so owned)
    /// <paramref name="image"/>, validating it against the source color space rather than the output pixel format,
    /// which may differ once an alpha channel or transparency expanded gray samples to RGB.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>A missing or structurally invalid profile, a source that is neither gray nor RGB (e.g. CMYK converted to
    ///   RGB), or a profile whose color space differs from the source's leaves the image without a profile.</item>
    ///   <item>When the output keeps the source's color family, the profile is attached (taking ownership of it).</item>
    ///   <item>When gray samples were expanded to <c>Rgb24</c>/<c>Rgba32</c> (or, at 16 bits, <c>Rgb48</c>/<c>Rgba64</c>,
    ///   converted at full 16-bit precision with alpha untouched), a supported gray TRC profile is applied
    ///   to the gray channels in place (so they become sRGB) and no profile is attached; an unsupported gray profile
    ///   (e.g. lookup-table-only) is dropped, since a gray profile cannot describe RGB pixels.</item>
    /// </list>
    /// </remarks>
    internal static RasterImage AttachSourceProfile(RasterImage image, byte[]? profile, IccColorSpace sourceColorSpace)
    {
        ArgumentNullException.ThrowIfNull(image);
        RasterImage bare = image.HasIccProfile ? image.WithIccProfileSharingBuffer(null) : image;
        if (profile is null || sourceColorSpace is not (IccColorSpace.Gray or IccColorSpace.Rgb)
            || !IccProfile.IsStructurallyValid(profile, out IccColorSpace profileSpace) || profileSpace != sourceColorSpace)
        {
            return bare;
        }

        bool sourceGray = sourceColorSpace == IccColorSpace.Gray;
        bool outputGray = image.Format.IsGrayFamily();
        if (sourceGray == outputGray)
        {
            return bare.WithIccProfileSharingBuffer(profile);
        }

        if (sourceGray && image.Format is PixelFormat.Rgb24 or PixelFormat.Rgba32 or PixelFormat.Rgb48 or PixelFormat.Rgba64
            && IccProfile.TryParse(profile, out IccProfile? parsed) && IccTransform.TryCreate(parsed) is { IsGray: true } transform)
        {
            transform.ApplyGrayToExpandedRgbInPlace(bare, parsed.GrayCurve);
        }

        return bare;
    }
}
