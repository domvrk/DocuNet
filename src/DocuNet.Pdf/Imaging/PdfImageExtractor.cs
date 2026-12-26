using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Ccitt;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;

namespace DocuNet.Pdf;

/// <summary>
/// Converts PDF image XObjects (§8.9.5) into canonical <see cref="RasterImage"/>s.
/// </summary>
/// <remarks>
/// <para>Supported input:</para>
/// <list type="bullet">
///   <item>
///     <c>/DCTDecode</c> (JPEG) streams, baseline, extended sequential or progressive, in a 1-, 3- or 4-component color
///     space. CMYK and YCCK samples are used as stored: an Adobe ink inversion is undone by the image's <c>/Decode</c>
///     array, which PDF writers add for it, and not assumed from the JPEG's <c>APP14</c> marker.
///   </item>
///   <item>
///     Uncompressed or Flate/LZW/RunLength/ASCIIHex/ASCII85 streams with 1, 2, 4, 8 or 16 bits per component in
///     <c>/DeviceGray</c>, <c>/DeviceRGB</c>, <c>/DeviceCMYK</c>, <c>/CalGray</c>, <c>/CalRGB</c>, <c>/ICCBased</c>
///     (by component count) and <c>/Indexed</c> over any of those (string or stream lookup table).
///   </item>
///   <item>
///     <c>/CCITTFaxDecode</c> fax streams, Group 4 (<c>/K &lt; 0</c>) and Group 3 one-dimensional (<c>/K 0</c>) or
///     two-dimensional (<c>/K &gt; 0</c>), with <c>/Columns</c>, <c>/Rows</c>, <c>/BlackIs1</c>, <c>/EncodedByteAlign</c>,
///     <c>/EndOfBlock</c> and (Group 3) <c>/EndOfLine</c> and <c>/DamagedRowsBeforeError</c>, as 1-bit gray images or
///     <c>/ImageMask</c> stencils.
///   </item>
///   <item>The <c>/Decode</c> array (e.g. <c>[1 0]</c> inverts a grayscale image) and <c>/ImageMask</c> stencils.</item>
///   <item>An <c>/SMask</c> soft mask, which turns the result into <see cref="PixelFormat.Rgba32"/>.</item>
///   <item>
///     A <c>/Mask</c> (when there is no <c>/SMask</c>), which also gives <see cref="PixelFormat.Rgba32"/>: a color key
///     array makes the pixels whose samples all lie in its ranges transparent, and an explicit <c>/ImageMask</c> stream
///     those it masks out. An explicit mask with more samples than the image keeps its detail: the result then has the
///     larger width and height of the two.
///   </item>
///   <item>
///     The ICC profile of an <c>/ICCBased</c> image (or <c>/Indexed</c> image over an <c>/ICCBased</c> base), or else the
///     <c>APP2</c> profile of a <c>/DCTDecode</c> image, is attached to the result (<see cref="RasterImage.HasIccProfile"/>)
///     when it is structurally valid and matches the <em>source</em> color space and <c>/N</c>. A gray image expanded to
///     <c>Rgba32</c> by its <c>/SMask</c> instead has a gray TRC profile applied (after <c>/Matte</c> is undone); CMYK
///     images, converted to RGB, never carry a profile. An unusable profile (corrupt, truncated, oversized, mismatched)
///     falls back to the <c>/Alternate</c> space when it has <c>/N</c> components, else to the device space. Profiles are
///     shared per profile stream and bounded in total by <see cref="ImageDecodeLimits.MaxTotalIccProfileBytes"/>.
///   </item>
/// </list>
/// <para>Output formats: 1-bit gray images and stencil masks give <c>Mono1</c> (1 = white / unpainted),
/// other gray images <c>Gray8</c>, color images <c>Rgb24</c> (16-bit samples keep their high byte), and images
/// with a soft mask, explicit mask or color key <c>Rgba32</c>.</para>
/// <para>
/// Every size is validated against <see cref="ImageDecodeLimits"/> before anything is allocated. Malformed or
/// unsupported images raise <see cref="PdfParseException"/>; images over the limits (and corrupt JPEG data) raise
/// <see cref="ImageCodecException"/>.
/// </para>
/// </remarks>
public static class PdfImageExtractor
{
    private const int MaxColorSpaceDepth = 8;

    /// <summary>Decode budget of an <c>/Indexed</c> lookup stream (at most 256 entries × 4 components are used).</summary>
    private const int MaxLookupBytes = 64 * 1024;

    /// <summary>Decodes <paramref name="image"/> into a <see cref="RasterImage"/>.</summary>
    /// <exception cref="PdfParseException">The image is malformed or uses an unsupported color space or codec.</exception>
    /// <exception cref="ImageCodecException">The image exceeds <paramref name="limits"/> or its JPEG data is corrupt.</exception>
    /// <remarks>In a lenient document (<see cref="PdfDocument.IsLenient"/>) damaged image data is repaired where possible.</remarks>
    public static RasterImage ToRasterImage(PdfImageXObject image, ImageDecodeLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        return DecodeImage(image, limits ?? ImageDecodeLimits.Default, ForDocument(image.Document));
    }

    /// <summary>
    /// Decodes <paramref name="image"/>; in lenient mode (<paramref name="warnings"/>) damaged data is repaired where
    /// possible and each repair is recorded: truncated JPEG or fax data keeps the part decoded before the damage,
    /// short sample data is zero-padded, a missing fax <c>/Columns</c> defaults to <c>/Width</c>, and a broken
    /// <c>/SMask</c>, <c>/Matte</c> or <c>/Mask</c> is dropped. Limits are enforced in every mode.
    /// </summary>
    internal static RasterImage DecodeImage(PdfImageXObject image, ImageDecodeLimits limits, PdfWarnings warnings) =>
        DecodeImage(image, limits, warnings, new PdfIccProfileCache(image.Document, limits));

    /// <summary>
    /// Like <see cref="DecodeImage(PdfImageXObject, ImageDecodeLimits, PdfWarnings)"/>, reading ICC profiles through
    /// <paramref name="iccProfiles"/>, which shares them (and their cumulative budget) across a render or extraction run.
    /// </summary>
    internal static RasterImage DecodeImage(PdfImageXObject image, ImageDecodeLimits limits, PdfWarnings warnings, PdfIccProfileCache iccProfiles) =>
        Decode(image, limits, allowSoftMask: true, warnings, iccProfiles);

    /// <summary>Silent lenient recovery for a lenient document, strict otherwise.</summary>
    private static PdfWarnings ForDocument(PdfDocument document) =>
        document.IsLenient ? new PdfWarnings(lenient: true, maxWarnings: 0) : PdfWarnings.Strict;

    /// <summary>Decodes every image XObject on <paramref name="page"/>, in resource-dictionary order.</summary>
    /// <exception cref="PdfParseException">An image is malformed or unsupported.</exception>
    /// <exception cref="ImageCodecException">An image exceeds the limits (including the per-page total).</exception>
    public static IReadOnlyList<RasterImage> ExtractImages(PdfPage page, ImageDecodeLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(page);
        return ExtractImages(page, limits, ForDocument(page.Document));
    }

    /// <summary>Like <see cref="ExtractImages(PdfPage, ImageDecodeLimits?)"/>, recovering damaged images in lenient mode.</summary>
    internal static IReadOnlyList<RasterImage> ExtractImages(PdfPage page, ImageDecodeLimits? limits, PdfWarnings warnings)
    {
        limits ??= ImageDecodeLimits.Default;

        var images = new List<RasterImage>();
        var iccProfiles = new PdfIccProfileCache(page.Document, limits);
        long total = 0;
        foreach (PdfImageXObject xobject in page.GetImageXObjects())
        {
            // Every buffer of the next image must fit in what is left of the per-page total, checked before decoding.
            long remaining = limits.MaxTotalPixelBytes - total;
            if (remaining <= 0)
            {
                throw ImageCodecException.LimitExceeded($"PDF: decoded page images exceed the {limits.MaxTotalPixelBytes} byte total limit");
            }

            ImageDecodeLimits budget = limits with
            {
                MaxPixelBufferBytes = Math.Min(remaining, limits.MaxPixelBufferBytes),
                MaxTotalPixelBytes = remaining,
            };
            RasterImage image = Decode(xobject, budget, allowSoftMask: true, warnings, iccProfiles);
            total += (long)image.Stride * image.Height;
            if (total > limits.MaxTotalPixelBytes)
            {
                throw ImageCodecException.LimitExceeded($"PDF: decoded page images exceed the {limits.MaxTotalPixelBytes} byte total limit");
            }

            images.Add(image);
        }

        return images;
    }

    private static RasterImage Decode(
        PdfImageXObject image, ImageDecodeLimits limits, bool allowSoftMask, PdfWarnings warnings, PdfIccProfileCache iccProfiles)
    {
        int width = image.Width;
        int height = image.Height;
        if (width <= 0 || height <= 0)
        {
            throw new PdfParseException($"Image /{image.Name} has an invalid size {width}x{height}");
        }

        if (width > limits.MaxWidth || height > limits.MaxHeight)
        {
            throw ImageCodecException.LimitExceeded(
                $"PDF: image /{image.Name} size {width}x{height} exceeds the {limits.MaxWidth}x{limits.MaxHeight} limit");
        }

        PdfDocument document = image.Document;
        PdfImageXObject? mask = null;
        RasterImage? alpha = null;
        if (allowSoftMask && !image.IsImageMask && image.Stream.Dictionary.Get("SMask", document) is PdfStream maskStream)
        {
            try
            {
                // Constructing the mask reads its /Filter chain, which may itself be malformed.
                mask = new PdfImageXObject(document, image.Name + "/SMask", maskStream);
                ValidateSoftMask(mask);
                alpha = Decode(mask, limits, allowSoftMask: false, warnings, iccProfiles);
            }
            catch (Exception ex) when (warnings.Lenient && IsCorruptData(ex))
            {
                warnings.Add($"Image /{image.Name}: the broken /SMask was ignored ({ex.Message})");
                mask = null;
                alpha = null;
            }
        }

        // An /SMask overrides /Mask (§11.6.5.3); a stencil has neither.
        PdfObject? maskEntry = allowSoftMask && !image.IsImageMask && image.Stream.Dictionary.Get("SMask", document) is not PdfStream
            ? image.Stream.Dictionary.Get("Mask", document)
            : null;
        if (maskEntry is not (null or PdfNull or PdfArray or PdfStream))
        {
            RejectMask($"Image /{image.Name}: /Mask must be an array or a stream, found {maskEntry}", warnings);
        }

        ColorKey? colorKey = maskEntry is PdfArray ranges ? new ColorKey(ranges, image, limits, warnings) : null;

        RasterImage result = DecodeBase(image, limits, mask, alpha, colorKey, warnings, iccProfiles, out ColorSpaceInfo colorSpace, out bool matteHandledInParentSpace);

        // The profile describes the source samples, so it is chosen (and validated) before the soft mask expands them.
        (byte[]? profile, IccColorSpace profileSpace) = SourceProfile(image, colorSpace, result, iccProfiles);

        if (mask is not null && alpha is not null)
        {
            byte[]? matte = null;
            bool applyMask = true;
            try
            {
                matte = matteHandledInParentSpace ? null : ReadMatte(mask, colorSpace, result, alpha);
            }
            catch (PdfParseException ex) when (warnings.Lenient && !ex.IsInputFailure)
            {
                warnings.Add($"Image /{image.Name}: the soft mask with a broken /Matte was ignored ({ex.Message})");
                applyMask = false;
            }

            if (applyMask)
            {
                // /Matte is undone in the source color space; a gray profile is then applied to the expanded channels.
                result = ApplySoftMask(result, alpha, matte, limits, image.Name, warnings.CancellationToken);
            }
        }

        if (colorKey?.Alpha is { } keyed)
        {
            result = ApplySoftMask(result, keyed, matte: null, limits, image.Name, warnings.CancellationToken);
        }
        else if (maskEntry is PdfStream explicitMask)
        {
            result = ApplyExplicitMask(result, image, explicitMask, limits, warnings, iccProfiles);
        }

        return IccColorConverter.AttachSourceProfile(result, profile, profileSpace);
    }

    /// <summary>
    /// The ICC profile describing an image's source samples, with the color space it must have: the validated profile
    /// of an <c>/ICCBased</c> space (or of the <c>/ICCBased</c> base of an <c>/Indexed</c> space), else the profile
    /// embedded in a <c>/DCTDecode</c> image's JPEG data. CMYK sources (converted to RGB here) and stencil masks get
    /// none.
    /// </summary>
    private static (byte[]? Profile, IccColorSpace ColorSpace) SourceProfile(
        PdfImageXObject image, ColorSpaceInfo colorSpace, RasterImage decoded, PdfIccProfileCache iccProfiles)
    {
        if (image.IsImageMask)
        {
            return (null, IccColorSpace.Unknown);
        }

        ColorSpaceInfo source = colorSpace.Model == ColorModel.Indexed ? colorSpace.Base! : colorSpace;
        if (source.IccStream is { } stream)
        {
            return (iccProfiles.Get(stream), PdfIccProfiles.ColorSpaceFor(source.Components));
        }

        // A JPEG's own APP2 profile, kept by DecodeJpeg when the PDF declares a device or CIE space.
        if (decoded.HasIccProfile && source.Model is ColorModel.Gray or ColorModel.Rgb && iccProfiles.TryCharge(decoded.IccProfile.Length))
        {
            return (decoded.GetIccProfileBytes(), source.Model == ColorModel.Gray ? IccColorSpace.Gray : IccColorSpace.Rgb);
        }

        return (null, IccColorSpace.Unknown);
    }

    /// <summary>Reports a malformed <c>/Mask</c>, which lenient mode ignores.</summary>
    /// <exception cref="PdfParseException">Strict mode.</exception>
    private static void RejectMask(string message, PdfWarnings warnings)
    {
        if (!warnings.Lenient)
        {
            throw new PdfParseException(message);
        }

        warnings.Add(message + "; it was ignored");
    }

    /// <summary>Decodes the image's own samples (no soft mask applied yet).</summary>
    private static RasterImage DecodeBase(
        PdfImageXObject image,
        ImageDecodeLimits limits,
        PdfImageXObject? mask,
        RasterImage? alpha,
        ColorKey? colorKey,
        PdfWarnings warnings,
        PdfIccProfileCache iccProfiles,
        out ColorSpaceInfo colorSpace,
        out bool matteHandledInParentSpace)
    {
        matteHandledInParentSpace = false;
        return image.ImageCodecFilter switch
        {
            null or "CCITTFaxDecode" => DecodeSamples(image, limits, mask, alpha, colorKey, warnings, iccProfiles, out colorSpace, out matteHandledInParentSpace),
            "DCTDecode" => DecodeJpeg(image, limits, mask, alpha, colorKey, warnings, iccProfiles, out colorSpace, out matteHandledInParentSpace),
            string codec => throw new PdfParseException($"Image /{image.Name} uses the unsupported image codec /{codec}"),
        };
    }

    /// <summary>True for errors caused by corrupt or unsupported data, as opposed to a limit violation.</summary>
    private static bool IsCorruptData(Exception ex) => ex switch
    {
        PdfParseException parse => !parse.IsInputFailure,
        PdfFilterException filter => !filter.IsLimitExceeded,
        ImageCodecException codec => !codec.IsLimitExceeded,
        _ => false,
    };

    /// <summary>A soft mask must be a plain <c>/DeviceGray</c> image (§11.6.5.3), not a stencil or a color image.</summary>
    private static void ValidateSoftMask(PdfImageXObject mask)
    {
        if (mask.IsImageMask)
        {
            throw new PdfParseException($"Image /{mask.Name} cannot be an /ImageMask stencil");
        }

        if (mask.ColorSpace is not PdfName csName || !csName.Is("DeviceGray"))
        {
            throw new PdfParseException($"Image /{mask.Name} must use /DeviceGray, found {mask.ColorSpace}");
        }
    }

    /// <summary>
    /// Reads the soft mask's <c>/Matte</c> color (in the parent's color space) and converts it to the parent's output
    /// samples (one gray or three RGB bytes); null when absent.
    /// </summary>
    private static byte[]? ReadMatte(PdfImageXObject mask, ColorSpaceInfo parentSpace, RasterImage color, RasterImage alpha)
    {
        PdfDocument document = mask.Document;
        PdfObject? value = mask.Stream.Dictionary.Get("Matte", document);
        if (value is null or PdfNull)
        {
            return null;
        }

        if (parentSpace.Model == ColorModel.Indexed)
        {
            throw new PdfParseException($"Image /{mask.Name}: /Matte is not supported for /Indexed images");
        }

        if (value is not PdfArray array || !array.TryGetNumbers(out double[] numbers, document)
            || numbers.Length != parentSpace.Components || !numbers.All(double.IsFinite))
        {
            throw new PdfParseException($"Image /{mask.Name} has a malformed /Matte {value}");
        }

        if (alpha.Width != color.Width || alpha.Height != color.Height)
        {
            throw new PdfParseException(
                $"Image /{mask.Name}: a soft mask with /Matte must match the image size ({alpha.Width}x{alpha.Height} vs {color.Width}x{color.Height})");
        }

        Span<byte> pixel = stackalloc byte[4];
        for (int i = 0; i < numbers.Length; i++)
        {
            pixel[i] = (byte)Math.Round(Math.Clamp(numbers[i], 0.0, 1.0) * 255.0);
        }

        byte[] matte = new byte[parentSpace.Model == ColorModel.Gray ? 1 : 3];
        WritePixel(matte, parentSpace.Model, pixel);
        return matte;
    }

    private static RasterImage DecodeJpeg(
        PdfImageXObject image,
        ImageDecodeLimits limits,
        PdfImageXObject? mask,
        RasterImage? alpha,
        ColorKey? colorKey,
        PdfWarnings warnings,
        PdfIccProfileCache iccProfiles,
        out ColorSpaceInfo colorSpace,
        out bool matteHandledInParentSpace)
    {
        matteHandledInParentSpace = false;
        colorSpace = ParseColorSpace(image.ColorSpace, image.Document, depth: 0, image.Name, iccProfiles);
        int declared = colorSpace.Model == ColorModel.Indexed ? 0 : colorSpace.Components;
        if (declared is not (1 or 3 or 4))
        {
            throw new PdfParseException(
                $"Image /{image.Name}: /DCTDecode images must use a 1-, 3- or 4-component color space, found {image.ColorSpace}");
        }

        bool hasBpc = image.Stream.Dictionary.ContainsKey("BitsPerComponent");
        if (hasBpc && image.BitsPerComponent != 8)
        {
            throw new PdfParseException($"Image /{image.Name}: /DCTDecode images must have /BitsPerComponent 8, found {image.BitsPerComponent}");
        }

        if (image.Stream.RawData.Length > limits.MaxInputBytes)
        {
            throw ImageCodecException.LimitExceeded($"PDF: image /{image.Name} stream of {image.Stream.RawData.Length} bytes exceeds the {limits.MaxInputBytes} byte limit");
        }

        // A JPEG file may legitimately be larger than its pixels (metadata, ICC profiles), but not without bound.
        long expected = (long)image.Width * image.Height * declared;
        long dctCap = (2 * expected) + (1L << 20) + limits.MaxIccProfileBytes;
        long budget = Math.Min(limits.MaxInputBytes, Math.Min(limits.MaxPixelBufferBytes + limits.MaxIccProfileBytes, dctCap));
        PdfDecodedStream encoded = DecodeStreamData(image, budget, warnings.CancellationToken);
        if (encoded.RemainingFilters.Count != 1)
        {
            throw new PdfParseException($"Image /{image.Name}: no filter may follow /DCTDecode");
        }

        byte[] jpeg = encoded.Data;
        if (jpeg.Length > limits.MaxInputBytes)
        {
            throw ImageCodecException.LimitExceeded($"PDF: image /{image.Name} JPEG data of {jpeg.Length} bytes exceeds the {limits.MaxInputBytes} byte limit");
        }

        long remainingIcc = iccProfiles.RemainingBytes;
        int jpegIccLimit = remainingIcc <= 0 ? 1 : (int)Math.Min(limits.MaxIccProfileBytes, remainingIcc);

        // The decoded soft mask stays in memory next to whatever the JPEG decoder allocates.
        long alphaBytes = alpha is null ? 0 : (long)alpha.Stride * alpha.Height;
        ImageDecodeLimits jpegLimits = limits with
        {
            MaxIccProfileBytes = jpegIccLimit,
            MaxTotalPixelBytes = Math.Max(1, limits.MaxTotalPixelBytes - alphaBytes),
        };

        JpegPdfImage result = JpegDecoder.DecodeForPdf(
            jpeg, jpegLimits, ReadColorTransform(image), warnings.Lenient, out string? recovery, warnings.CancellationToken);
        if (recovery is not null)
        {
            warnings.Add($"Image /{image.Name}: damaged JPEG data was partially recovered ({recovery})");
        }

        if (result.Width != image.Width || result.Height != image.Height)
        {
            throw new PdfParseException(
                $"Image /{image.Name}: JPEG size {result.Width}x{result.Height} does not match /Width {image.Width} /Height {image.Height}");
        }

        int components = result.Image switch
        {
            null => 4,
            { Format: PixelFormat.Gray8 } => 1,
            _ => 3,
        };
        if (components != declared)
        {
            throw new PdfParseException(
                $"Image /{image.Name}: the JPEG has {components} component(s) but /ColorSpace {image.ColorSpace} needs {declared}");
        }

        if (result.Image is not { } decoded)
        {
            // CMYK samples go through /Decode, /Matte and the conversion to RGB like those of any other CMYK image.
            var layout = new SampleLayout(result.Width, result.Height, components, BitsPerComponent: 8, RowBytes: result.Width * components);
            colorKey?.Build(result.CmykSamples!, layout);
            return DecodeCmyk(image, result.CmykSamples!, layout, colorSpace, limits, mask, alpha, warnings, out matteHandledInParentSpace);
        }

        colorKey?.Build(
            decoded.ReadOnlyData, new SampleLayout(result.Width, result.Height, components, BitsPerComponent: 8, RowBytes: decoded.Stride));

        // The JPEG's own ICC profile (if any) is kept for the caller, which uses it only when the PDF color space has
        // no /ICCBased profile of its own. `decoded` is freshly allocated and owned exclusively here, so no copy is needed.
        byte[][]? luts = BuildComponentLuts(image, components, bitsPerComponent: 8);
        if (luts is null)
        {
            return decoded;
        }

        // Apply a non-default /Decode mapping (e.g. [1 0 1 0 1 0] for an inverted JPEG) to the decoded samples in place.
        Span<byte> pixels = decoded.Data;
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = luts[i % components][pixels[i]];
        }

        return decoded;
    }

    /// <summary>Reads <c>/ColorTransform</c> from the <c>/DCTDecode</c> step's <c>/DecodeParms</c>; null when absent.</summary>
    private static int? ReadColorTransform(PdfImageXObject image)
    {
        foreach (PdfFilterStep step in image.Filters)
        {
            if (step.Name == "DCTDecode" && step.DecodeParms is { } parms && parms.TryGetInt("ColorTransform", out int transform, image.Document))
            {
                return transform;
            }
        }

        return null;
    }

    /// <summary>Decodes an image whose stream holds raw samples (after the general-purpose filters).</summary>
    private static RasterImage DecodeSamples(
        PdfImageXObject image,
        ImageDecodeLimits limits,
        PdfImageXObject? mask,
        RasterImage? alpha,
        ColorKey? colorKey,
        PdfWarnings warnings,
        PdfIccProfileCache iccProfiles,
        out ColorSpaceInfo colorSpace,
        out bool matteHandledInParentSpace)
    {
        matteHandledInParentSpace = false;
        PdfDocument document = image.Document;
        int width = image.Width;
        int height = image.Height;
        // Fax images are bilevel by definition; tolerate writers that omit /BitsPerComponent for them.
        int bpc = image.BitsPerComponent == 0 && image.ImageCodecFilter is not null ? 1 : image.BitsPerComponent;

        colorSpace = image.IsImageMask
            ? ColorSpaceInfo.Gray
            : ParseColorSpace(image.ColorSpace, document, depth: 0, image.Name, iccProfiles);

        if (bpc is not (1 or 2 or 4 or 8 or 16) || (colorSpace.Model == ColorModel.Indexed && bpc == 16))
        {
            throw new PdfParseException($"Image /{image.Name} has an unsupported /BitsPerComponent {bpc}");
        }

        int components = colorSpace.Model == ColorModel.Indexed ? 1 : colorSpace.Components;
        long rowBytes = ((long)width * components * bpc + 7) / 8;
        CheckBuffer(rowBytes * height, limits, image.Name, "sample data");

        // No filter step may produce more than the caller's pixel buffer limit or the samples needed (plus PNG predictor tag bytes).
        long expected = rowBytes * height;
        byte[] samples;
        if (image.ImageCodecFilter is null)
        {
            if (image.Stream.RawData.Length > limits.MaxInputBytes)
            {
                throw ImageCodecException.LimitExceeded(
                    $"PDF: image /{image.Name} stream of {image.Stream.RawData.Length} bytes exceeds the {limits.MaxInputBytes} byte limit");
            }

            long decodeBudget = Math.Min(limits.MaxPixelBufferBytes, expected + height + Math.Max(4096, expected / 16));
            samples = DecodeStreamData(image, decodeBudget, warnings.CancellationToken, expected).Data;
        }
        else
        {
            if (bpc != 1 || components != 1)
            {
                throw new PdfParseException(
                    $"Image /{image.Name}: /CCITTFaxDecode images must have one 1-bit component, found {components} x {bpc} bits");
            }

            samples = DecodeCcitt(image, limits, (int)expected, warnings);
        }

        if (samples.Length < expected)
        {
            if (!warnings.Lenient)
            {
                throw new PdfParseException(
                    $"Image /{image.Name} is truncated: {samples.Length} bytes of sample data, {expected} expected");
            }

            // Lenient: keep the rows that are there; the missing tail is zero-filled (the buffer was checked above).
            warnings.Add($"Image /{image.Name} is truncated: {samples.Length} of {expected} bytes of sample data; the rest was zero-filled");
            byte[] padded = new byte[expected];
            samples.CopyTo(padded, 0);
            samples = padded;
        }

        var layout = new SampleLayout(width, height, components, bpc, (int)rowBytes);
        colorKey?.Build(samples, layout);

        if (image.IsImageMask)
        {
            // Stencil: sample 0 paints (black) and 1 leaves the page alone (white), unless /Decode is [1 0].
            return ToMono(samples, layout, Inverted(image, image.Name), limits, image.Name);
        }

        if (colorSpace.Model == ColorModel.Gray && bpc == 1 && TryGetMonoDecode(image, out bool invert))
        {
            return ToMono(samples, layout, invert, limits, image.Name);
        }

        if (colorSpace.Model == ColorModel.Indexed)
        {
            return DecodeIndexed(image, samples, layout, colorSpace, limits, warnings.CancellationToken);
        }

        return colorSpace.Model == ColorModel.Cmyk
            ? DecodeCmyk(image, samples, layout, colorSpace, limits, mask, alpha, warnings, out matteHandledInParentSpace)
            : DecodeDirect(
                image, samples, layout, colorSpace, limits, warnings.CancellationToken, samplesArePrivate: document.AllocatesDecodedData(image.Filters));
    }

    /// <summary>Converts CMYK samples to RGB, undoing the soft mask's <c>/Matte</c> (if any) in CMYK space.</summary>
    private static RasterImage DecodeCmyk(
        PdfImageXObject image,
        byte[] samples,
        SampleLayout layout,
        ColorSpaceInfo colorSpace,
        ImageDecodeLimits limits,
        PdfImageXObject? mask,
        RasterImage? alpha,
        PdfWarnings warnings,
        out bool matteHandledInParentSpace)
    {
        matteHandledInParentSpace = false;
        byte[]? cmykMatte = null;
        RasterImage? cmykAlpha = null;
        if (mask is not null && alpha is not null)
        {
            try
            {
                cmykMatte = ReadRawMatte(mask, colorSpace, layout.Width, layout.Height, alpha);
            }
            catch (PdfParseException ex) when (warnings.Lenient && !ex.IsInputFailure)
            {
                cmykMatte = null; // reported (and the soft mask dropped) when the caller reads /Matte again
            }

            if (cmykMatte is not null)
            {
                if (alpha.Format != PixelFormat.Gray8)
                {
                    CheckPixelBuffer(alpha.Width, alpha.Height, PixelFormat.Gray8, limits, image.Name + "/SMask");
                }

                cmykAlpha = alpha.Format == PixelFormat.Gray8 ? alpha : alpha.ConvertTo(PixelFormat.Gray8);
                matteHandledInParentSpace = true;
            }
        }

        return DecodeDirect(
            image, samples, layout, colorSpace, limits, warnings.CancellationToken, cmykMatte: cmykMatte, cmykAlpha: cmykAlpha);
    }

    /// <summary>
    /// Decodes a <c>/CCITTFaxDecode</c> stream (Group 4 for <c>/K &lt; 0</c>, Group 3 1D for <c>/K 0</c>, Group 3 2D
    /// for <c>/K &gt; 0</c>) into packed 1-bit samples, with <c>/BlackIs1</c> deciding what a 1 bit means. Rows missing
    /// at the end of the data are left white.
    /// </summary>
    /// <remarks>
    /// Per ISO 32000-1 Table 11, with <c>/EndOfBlock true</c> (the default) the data is terminated by EOFB (Group 4) or
    /// RTC (Group 3) and <c>/Rows</c> is not used: up to <c>/Height</c> rows are decoded. Only with
    /// <c>/EndOfBlock false</c> does <c>/Rows</c> (when positive) cap the decoded rows. For Group 3,
    /// <c>/EndOfLine true</c> requires an EOL code before every row, and then up to <c>/DamagedRowsBeforeError</c> rows
    /// that fail to decode are concealed (a copy of the preceding good row; white for the first row and for consecutive
    /// damaged rows) and skipped up to the next EOL before the image is rejected; without <c>/EndOfLine true</c> that
    /// entry is ignored. Corrupt fax data or malformed parameters raise <see cref="PdfParseException"/>, so a renderer skips just this image.
    /// </remarks>
    private static byte[] DecodeCcitt(PdfImageXObject image, ImageDecodeLimits limits, int sampleBytes, PdfWarnings warnings)
    {
        if (image.Stream.RawData.Length > limits.MaxInputBytes)
        {
            throw ImageCodecException.LimitExceeded(
                $"PDF: image /{image.Name} stream of {image.Stream.RawData.Length} bytes exceeds the {limits.MaxInputBytes} byte limit");
        }

        CheckBuffer(CcittCoding.ScratchBytes(image.Width), limits, image.Name, "CCITT change-position buffers");
        PdfDecodedStream encoded = DecodeStreamData(image, Math.Min(limits.MaxInputBytes, limits.MaxPixelBufferBytes), warnings.CancellationToken);
        if (encoded.RemainingFilters.Count != 1)
        {
            throw new PdfParseException($"Image /{image.Name}: no filter may follow /CCITTFaxDecode");
        }

        PdfDictionary parms = encoded.RemainingFilters[0].DecodeParms ?? PdfDictionary.Empty;
        int k = ReadCcittInt(image, parms, "K", 0, allowNegative: true);

        // The default /Columns is 1728 (a standard fax line); lenient readers assume the image width instead.
        int columns = ReadCcittInt(image, parms, "Columns", warnings.Lenient ? image.Width : 1728, allowNegative: false);
        if (columns != image.Width)
        {
            throw new PdfParseException($"Image /{image.Name}: /Columns {columns} does not match /Width {image.Width}");
        }

        int declaredRows = ReadCcittInt(image, parms, "Rows", 0, allowNegative: false);
        int damagedRowsBeforeError = ReadCcittInt(image, parms, "DamagedRowsBeforeError", 0, allowNegative: false);
        bool endOfBlock = ReadCcittBoolean(image, parms, "EndOfBlock", defaultValue: true);
        bool endOfLine = ReadCcittBoolean(image, parms, "EndOfLine", defaultValue: false);
        if (k < 0 && endOfLine)
        {
            throw new PdfParseException($"Image /{image.Name}: /CCITTFaxDecode /EndOfLine true is not supported for Group 4 (/K < 0)");
        }

        bool blackIs1 = ReadCcittBoolean(image, parms, "BlackIs1", defaultValue: false);
        bool encodedByteAlign = ReadCcittBoolean(image, parms, "EncodedByteAlign", defaultValue: false);
        int rows = !endOfBlock && declaredRows > 0 ? Math.Min(declaredRows, image.Height) : image.Height;

        // The decoder leaves rows missing from the data white; rows past the decoded ones are whitened here (white
        // is a 1 bit unless /BlackIs1).
        byte[] samples = new byte[sampleBytes];
        int stride = (int)(((long)image.Width + 7) / 8);
        if (!blackIs1)
        {
            samples.AsSpan(rows * stride).Fill(0xFF);
        }

        // ISO 32000-1 Table 11: /DamagedRowsBeforeError applies only with /EndOfLine true.
        int damagedRowsBudget = endOfLine ? damagedRowsBeforeError : 0;
        CcittGroup3Mode group3Mode = k == 0 ? CcittGroup3Mode.OneDimensional : CcittGroup3Mode.TwoDimensional;
        try
        {
            (int decodedRows, bool corrupt, bool endedWithoutMarker, int damagedRows) = k < 0
                ? DecodeCcittGroup4(encoded.Data, samples.AsSpan(0, rows * stride), image.Width, rows, blackIs1, encodedByteAlign, warnings.Lenient, warnings.CancellationToken)
                : DecodeCcittGroup3(
                    encoded.Data,
                    samples.AsSpan(0, rows * stride),
                    image.Width,
                    rows,
                    new CcittGroup3Options
                    {
                        Mode = group3Mode,
                        BlackIs1 = blackIs1,
                        EncodedByteAlign = encodedByteAlign,
                        EndOfLine = endOfLine,
                        DamagedRowsBeforeError = damagedRowsBudget,
                        Lenient = warnings.Lenient,
                    },
                    warnings.CancellationToken);

            if (damagedRows > 0)
            {
                warnings.Add($"Image /{image.Name}: {damagedRows} damaged CCITT fax row(s) were repaired by repeating the preceding good row (or with white for the first row or consecutive damaged rows)");
            }

            if (corrupt)
            {
                warnings.Add($"Image /{image.Name}: corrupt or truncated CCITT fax data after {decodedRows} of {rows} rows; the rest was left white");
            }
            else if (endOfBlock && endedWithoutMarker)
            {
                string marker = k < 0 ? "EOFB" : "RTC";
                string message = $"Image /{image.Name}: CCITT fax stream ended after {decodedRows} of {rows} rows without an {marker} marker";
                if (!warnings.Lenient)
                {
                    throw new PdfParseException(message);
                }

                warnings.Add(message + "; the rest was left white");
            }
        }
        catch (ImageCodecException ex) when (!ex.IsLimitExceeded)
        {
            throw new PdfParseException($"Image /{image.Name}: corrupt CCITT fax data ({ex.Message})", ex);
        }

        return samples;
    }

    private static (int Rows, bool Corrupt, bool EndedWithoutMarker, int DamagedRows) DecodeCcittGroup4(
        ReadOnlySpan<byte> data, Span<byte> output, int width, int rows, bool blackIs1, bool encodedByteAlign, bool lenient,
        CancellationToken cancellationToken)
    {
        var options = new CcittGroup4Options { BlackIs1 = blackIs1, EncodedByteAlign = encodedByteAlign, Lenient = lenient };
        CcittGroup4DecodeResult result = CcittGroup4.DecodeRows(data, output, width, rows, options, scratch: null, cancellationToken);
        return (result.Rows, result.StopReason == CcittGroup4StopReason.CorruptData, result.StopReason == CcittGroup4StopReason.EndOfData, 0);
    }

    private static (int Rows, bool Corrupt, bool EndedWithoutMarker, int DamagedRows) DecodeCcittGroup3(
        ReadOnlySpan<byte> data, Span<byte> output, int width, int rows, CcittGroup3Options options, CancellationToken cancellationToken)
    {
        CcittGroup3DecodeResult result = CcittGroup3.DecodeRows(data, output, width, rows, options, scratch: null, cancellationToken);
        return (result.Rows, result.StopReason == CcittGroup3StopReason.CorruptData, result.StopReason == CcittGroup3StopReason.EndOfData, result.DamagedRows);
    }

    /// <summary>Reads an integer <c>/CCITTFaxDecode</c> parameter, rejecting a wrongly typed or (unless allowed) negative value.</summary>
    private static int ReadCcittInt(PdfImageXObject image, PdfDictionary parms, string key, int defaultValue, bool allowNegative)
    {
        PdfObject? value = parms.Get(key, image.Document);
        if (value is null or PdfNull)
        {
            return defaultValue;
        }

        if (value is not PdfInteger integer || integer.Value is < int.MinValue or > int.MaxValue || (!allowNegative && integer.Value < 0))
        {
            throw new PdfParseException($"Image /{image.Name}: /CCITTFaxDecode /{key} must be a{(allowNegative ? "n" : " non-negative")} integer, found {value}");
        }

        return (int)integer.Value;
    }

    /// <summary>Reads a boolean <c>/CCITTFaxDecode</c> parameter, rejecting a wrongly typed value.</summary>
    private static bool ReadCcittBoolean(PdfImageXObject image, PdfDictionary parms, string key, bool defaultValue)
    {
        PdfObject? value = parms.Get(key, image.Document);
        return value switch
        {
            null or PdfNull => defaultValue,
            PdfBoolean boolean => boolean.Value,
            _ => throw new PdfParseException($"Image /{image.Name}: /CCITTFaxDecode /{key} must be a boolean, found {value}"),
        };
    }

    private static byte[]? ReadRawMatte(PdfImageXObject mask, ColorSpaceInfo parentSpace, int width, int height, RasterImage alpha)
    {
        PdfDocument document = mask.Document;
        PdfObject? value = mask.Stream.Dictionary.Get("Matte", document);
        if (value is null or PdfNull)
        {
            return null;
        }

        if (value is not PdfArray array || !array.TryGetNumbers(out double[] numbers, document)
            || numbers.Length != parentSpace.Components || !numbers.All(double.IsFinite))
        {
            throw new PdfParseException($"Image /{mask.Name} has a malformed /Matte {value}");
        }

        if (alpha.Width != width || alpha.Height != height)
        {
            throw new PdfParseException(
                $"Image /{mask.Name}: a soft mask with /Matte must match the image size ({alpha.Width}x{alpha.Height} vs {width}x{height})");
        }

        byte[] matte = new byte[numbers.Length];
        for (int i = 0; i < numbers.Length; i++)
        {
            matte[i] = (byte)Math.Round(Math.Clamp(numbers[i], 0.0, 1.0) * 255.0);
        }

        return matte;
    }

    /// <summary>Converts gray, RGB or CMYK samples to Gray8 or Rgb24 pixels.</summary>
    /// <remarks>
    /// With <paramref name="samplesArePrivate"/> (nothing else refers to <paramref name="samples"/>), samples that already
    /// are the pixels become the image's buffer without a copy.
    /// </remarks>
    private static RasterImage DecodeDirect(
        PdfImageXObject image,
        byte[] samples,
        SampleLayout layout,
        ColorSpaceInfo colorSpace,
        ImageDecodeLimits limits,
        CancellationToken cancellationToken,
        bool samplesArePrivate = false,
        byte[]? cmykMatte = null,
        RasterImage? cmykAlpha = null)
    {
        int effectiveBpc = Math.Min(layout.BitsPerComponent, 8);
        byte[][] luts = BuildComponentLuts(image, layout.Components, layout.BitsPerComponent) ?? IdentityLuts(layout.Components, effectiveBpc);

        PixelFormat format = colorSpace.Model == ColorModel.Gray ? PixelFormat.Gray8 : PixelFormat.Rgb24;
        int outputBytes = CheckPixelBuffer(layout.Width, layout.Height, format, limits, image.Name);
        var converter = new PdfSampleConverter(layout.BitsPerComponent, luts, (long)layout.Width * layout.Height * layout.Components);
        bool isCmyk = colorSpace.Model == ColorModel.Cmyk;
        if (samplesArePrivate && !isCmyk && converter.IsIdentityMapping && samples.Length == outputBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new RasterImage(layout.Width, layout.Height, format, samples);
        }

        // An unpacked CMYK row takes 4 bytes per pixel: more than the pixels of a one-row image, or its packed samples.
        int cmykRowBytes = isCmyk ? CheckBuffer((long)layout.Width * layout.Components, limits, image.Name, "CMYK row buffer") : 0;
        byte[] output = new byte[outputBytes];
        int outputStride = format.CalculateStride(layout.Width);
        byte[] cmykRow = new byte[cmykRowBytes];
        for (int y = 0; y < layout.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = samples.AsSpan(y * layout.RowBytes, layout.RowBytes);
            Span<byte> outputRow = output.AsSpan(y * outputStride, outputStride);
            if (!isCmyk)
            {
                converter.MapRow(row, outputRow);
                continue;
            }

            converter.MapRow(row, cmykRow);
            if (cmykMatte is not null)
            {
                // Undo CMYK /Matte premixing in CMYK space before the nonlinear CMYK -> RGB conversion (§11.6.5.3).
                ReadOnlySpan<byte> alphaRow = cmykAlpha!.GetReadOnlyRowSpan(y);
                for (int x = 0; x < layout.Width; x++)
                {
                    Unpremultiply(cmykRow.AsSpan(x * 4, 4), cmykMatte, alphaRow[x]);
                }
            }

            PdfSampleConverter.CmykToRgb(cmykRow, outputRow);
        }

        return new RasterImage(layout.Width, layout.Height, format, output);
    }

    private static RasterImage DecodeIndexed(
        PdfImageXObject image,
        byte[] samples,
        SampleLayout layout,
        ColorSpaceInfo colorSpace,
        ImageDecodeLimits limits,
        CancellationToken cancellationToken)
    {
        int bpc = layout.BitsPerComponent;
        int maxSample = (1 << bpc) - 1;
        int hival = colorSpace.HiVal;
        byte[] palette = colorSpace.Palette!;
        int baseComponents = colorSpace.Base!.Components;

        // Map every possible sample to a palette index through /Decode (default [0 2^bpc-1]).
        double dmin = 0;
        double dmax = maxSample;
        if (TryGetDecode(image, components: 1, out double[] decode))
        {
            dmin = decode[0];
            dmax = decode[1];
        }

        int[] indexOf = new int[maxSample + 1];
        for (int s = 0; s <= maxSample; s++)
        {
            double mapped = dmin + (s * (dmax - dmin) / maxSample);
            indexOf[s] = (int)Math.Clamp(Math.Round(mapped), 0, hival);
        }

        PixelFormat format = colorSpace.Base.Model == ColorModel.Gray ? PixelFormat.Gray8 : PixelFormat.Rgb24;
        byte[] output = new byte[CheckPixelBuffer(layout.Width, layout.Height, format, limits, image.Name)];
        int outputStride = format.CalculateStride(layout.Width);

        // The output of every possible sample: a gray level, or an index into the RGB colors.
        byte[] levels = new byte[maxSample + 1];
        uint[] colors = new uint[256];
        Span<byte> color = stackalloc byte[3];
        for (int s = 0; s <= maxSample; s++)
        {
            WritePixel(color, colorSpace.Base.Model, palette.AsSpan(indexOf[s] * baseComponents, baseComponents));
            levels[s] = format == PixelFormat.Gray8 ? color[0] : (byte)s;
            colors[s] = (uint)(color[0] | (color[1] << 8) | (color[2] << 16));
        }

        var converter = new PdfSampleConverter(bpc, [levels], (long)layout.Width * layout.Height);

        // One byte per pixel, so always smaller than the RGB output checked above.
        byte[] indexRow = format == PixelFormat.Gray8 ? [] : new byte[layout.Width];
        for (int y = 0; y < layout.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = samples.AsSpan(y * layout.RowBytes, layout.RowBytes);
            Span<byte> outputRow = output.AsSpan(y * outputStride, outputStride);
            if (format == PixelFormat.Gray8)
            {
                converter.MapRow(row, outputRow);
            }
            else
            {
                converter.MapRow(row, indexRow);
                PdfSampleConverter.PaletteToRgb(indexRow, colors, outputRow);
            }
        }

        return new RasterImage(layout.Width, layout.Height, format, output);
    }

    /// <summary>Writes one pixel of <paramref name="model"/> components as Gray8 or Rgb24.</summary>
    private static void WritePixel(Span<byte> output, ColorModel model, ReadOnlySpan<byte> pixel)
    {
        switch (model)
        {
            case ColorModel.Gray:
                output[0] = pixel[0];
                break;
            case ColorModel.Rgb:
                pixel[..3].CopyTo(output);
                break;
            default:
                PdfSampleConverter.CmykToRgb(pixel[..4], output[..3]);
                break;
        }
    }

    private static RasterImage ToMono(byte[] samples, SampleLayout layout, bool invert, ImageDecodeLimits limits, string name)
    {
        int stride = CheckPixelBuffer(layout.Width, 1, PixelFormat.Mono1, limits, name);
        byte[] output = new byte[CheckPixelBuffer(layout.Width, layout.Height, PixelFormat.Mono1, limits, name)];
        for (int y = 0; y < layout.Height; y++)
        {
            ReadOnlySpan<byte> row = samples.AsSpan(y * layout.RowBytes, stride);
            Span<byte> target = output.AsSpan(y * stride, stride);
            row.CopyTo(target);
            if (invert)
            {
                for (int i = 0; i < target.Length; i++)
                {
                    target[i] = (byte)~target[i];
                }
            }
        }

        return new RasterImage(layout.Width, layout.Height, PixelFormat.Mono1, output);
    }

    private static RasterImage ApplySoftMask(
        RasterImage color, RasterImage alpha, byte[]? matte, ImageDecodeLimits limits, string name, CancellationToken cancellationToken)
    {
        if (alpha.Format != PixelFormat.Gray8)
        {
            CheckPixelBuffer(alpha.Width, alpha.Height, PixelFormat.Gray8, limits, name + "/SMask");
        }

        RasterImage gray = alpha.Format == PixelFormat.Gray8 ? alpha : alpha.ConvertTo(PixelFormat.Gray8);
        int bytes = CheckPixelBuffer(color.Width, color.Height, PixelFormat.Rgba32, limits, name);
        RasterImage rgba = color.Format == PixelFormat.Rgba32 ? color : color.ConvertTo(PixelFormat.Rgba32);
        Span<byte> pixels = rgba.Data[..bytes];

        // The soft mask may have its own resolution; sample it nearest-neighbour onto the image grid
        // (§11.6.5.3), at the pixel centres as for an explicit /Mask, so a mask of another size is not shifted.
        // The column table takes 4 bytes per column, so never more than the RGBA pixels checked above.
        int[] maskColumns = new int[color.Width];
        for (int x = 0; x < maskColumns.Length; x++)
        {
            maskColumns[x] = NearestSample(x, gray.Width, color.Width);
        }

        for (int y = 0; y < color.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> maskRow = gray.GetReadOnlyRowSpan(NearestSample(y, gray.Height, color.Height));
            Span<byte> row = pixels.Slice(y * rgba.Stride, rgba.Stride);
            for (int x = 0; x < maskColumns.Length; x++)
            {
                byte a = maskRow[maskColumns[x]];
                row[(x * 4) + 3] = a;
                if (matte is not null)
                {
                    Unpremultiply(row.Slice(x * 4, 3), matte, a);
                }
            }
        }

        return rgba;
    }

    /// <summary>
    /// Applies an explicit <c>/Mask</c> image (§8.9.6.3): image pixels under a masked-out stencil sample become
    /// transparent. The two may differ in resolution; the result takes the larger size in each direction, so a
    /// high-resolution mask over a low-resolution (even 1 × 1) image keeps its detail.
    /// </summary>
    private static RasterImage ApplyExplicitMask(
        RasterImage color, PdfImageXObject image, PdfStream maskStream, ImageDecodeLimits limits, PdfWarnings warnings, PdfIccProfileCache iccProfiles)
    {
        RasterImage stencil;
        try
        {
            var mask = new PdfImageXObject(image.Document, image.Name + "/Mask", maskStream);
            if (!mask.IsImageMask)
            {
                throw new PdfParseException($"Image /{mask.Name} must be an /ImageMask stencil");
            }

            stencil = Decode(mask, limits, allowSoftMask: false, warnings, iccProfiles);
        }
        catch (Exception ex) when (warnings.Lenient && IsCorruptData(ex))
        {
            warnings.Add($"Image /{image.Name}: the broken /Mask was ignored ({ex.Message})");
            return color;
        }

        int width = Math.Max(color.Width, stencil.Width);
        int height = Math.Max(color.Height, stencil.Height);
        byte[] output = new byte[CheckPixelBuffer(width, height, PixelFormat.Rgba32, limits, image.Name)];
        RasterImage source = color.Format == PixelFormat.Rgba32 ? color : color.ConvertTo(PixelFormat.Rgba32);
        for (int y = 0; y < height; y++)
        {
            warnings.CancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> colorRow = source.GetReadOnlyRowSpan(NearestSample(y, source.Height, height));
            ReadOnlySpan<byte> stencilRow = stencil.GetReadOnlyRowSpan(NearestSample(y, stencil.Height, height)); // Mono1: 0 paints
            Span<byte> row = output.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < width; x++)
            {
                colorRow.Slice(NearestSample(x, source.Width, width) * 4, 4).CopyTo(row.Slice(x * 4, 4));
                int s = NearestSample(x, stencil.Width, width);
                if ((stencilRow[s >> 3] & (0x80 >> (s & 7))) != 0)
                {
                    row[(x * 4) + 3] = 0;
                }
            }
        }

        return new RasterImage(width, height, PixelFormat.Rgba32, output, color.DpiX, color.DpiY);
    }

    /// <summary>The sample, of <paramref name="sourceSize"/>, under the centre of pixel <paramref name="index"/> of <paramref name="size"/>.</summary>
    private static int NearestSample(int index, int sourceSize, int size) => (int)(((2L * index) + 1) * sourceSize / (2L * size));

    /// <summary>
    /// Undoes <c>/Matte</c> pre-blending (§11.6.5.3): the stored color is <c>c = m + α(c' − m)</c>, so the straight
    /// color is <c>c' = m + (c − m) / α</c>, clamped to the valid range. Fully transparent pixels keep their color.
    /// </summary>
    private static void Unpremultiply(Span<byte> samples, byte[] matte, int alpha)
    {
        if (alpha == 0)
        {
            return;
        }

        for (int c = 0; c < samples.Length; c++)
        {
            int m = matte[matte.Length == 1 ? 0 : c];
            int value = m + ((((samples[c] - m) * 255) + ((alpha / 2) * Math.Sign(samples[c] - m))) / alpha);
            samples[c] = (byte)Math.Clamp(value, 0, 255);
        }
    }

    /// <summary>
    /// Builds one lookup table per component mapping each (8-bit-capped) sample to its 0..255 output through
    /// <c>/Decode</c>, or returns null when the image has the default mapping.
    /// </summary>
    private static byte[][]? BuildComponentLuts(PdfImageXObject image, int components, int bitsPerComponent)
    {
        if (!TryGetDecode(image, components, out double[] decode))
        {
            return null;
        }

        int effectiveBpc = Math.Min(bitsPerComponent, 8);
        int maxSample = (1 << effectiveBpc) - 1;
        var luts = new byte[components][];
        for (int c = 0; c < components; c++)
        {
            double dmin = decode[2 * c];
            double dmax = decode[(2 * c) + 1];
            var lut = new byte[maxSample + 1];
            for (int s = 0; s <= maxSample; s++)
            {
                double value = dmin + (s * (dmax - dmin) / maxSample);
                lut[s] = (byte)Math.Round(Math.Clamp(value, 0.0, 1.0) * 255.0);
            }

            luts[c] = lut;
        }

        return luts;
    }

    private static byte[][] IdentityLuts(int components, int bpc)
    {
        int maxSample = (1 << bpc) - 1;
        var lut = new byte[maxSample + 1];
        for (int s = 0; s <= maxSample; s++)
        {
            lut[s] = (byte)((s * 255 + (maxSample / 2)) / maxSample);
        }

        var luts = new byte[components][];
        Array.Fill(luts, lut);
        return luts;
    }

    /// <summary>Reads a <c>/Decode</c> array with <c>2 × components</c> finite numbers; false when absent.</summary>
    private static bool TryGetDecode(PdfImageXObject image, int components, out double[] decode)
    {
        PdfDocument document = image.Document;
        PdfObject? value = image.Stream.Dictionary.Get("Decode", document);
        if (value is null or PdfNull)
        {
            decode = [];
            return false;
        }

        if (value is not PdfArray array || !array.TryGetNumbers(out decode, document)
            || decode.Length != 2 * components || !decode.All(double.IsFinite))
        {
            throw new PdfParseException($"Image /{image.Name} has a malformed /Decode array {value}");
        }

        return true;
    }

    /// <summary>True when the 1-bit image's <c>/Decode</c> is <c>[1 0]</c> (sample 0 means white).</summary>
    private static bool Inverted(PdfImageXObject image, string name)
    {
        if (!TryGetDecode(image, components: 1, out double[] decode))
        {
            return false;
        }

        if (decode is [0, 1])
        {
            return false;
        }

        if (decode is [1, 0])
        {
            return true;
        }

        throw new PdfParseException($"Image /{name}: unsupported stencil /Decode [{decode[0]} {decode[1]}]");
    }

    /// <summary>For 1-bit gray images: succeeds when <c>/Decode</c> is absent, <c>[0 1]</c> or <c>[1 0]</c>.</summary>
    private static bool TryGetMonoDecode(PdfImageXObject image, out bool invert)
    {
        invert = false;
        if (!TryGetDecode(image, components: 1, out double[] decode))
        {
            return true;
        }

        if (decode is [0, 1])
        {
            return true;
        }

        if (decode is [1, 0])
        {
            invert = true;
            return true;
        }

        return false;
    }

    private static ColorSpaceInfo ParseColorSpace(PdfObject? value, PdfDocument document, int depth, string name, PdfIccProfileCache iccProfiles)
    {
        if (depth > MaxColorSpaceDepth)
        {
            throw new PdfParseException($"Image /{name}: color space nesting is too deep");
        }

        PdfObject resolved = document.Resolve(value);
        switch (resolved)
        {
            case PdfName family:
                return FromFamily(family.Value, name);

            case PdfArray { Count: > 0 } array when array.TryGetName(0, out PdfName family, document):
                return FromArray(array, family.Value, document, depth, name, iccProfiles);

            case PdfNull:
                throw new PdfParseException($"Image /{name} has no /ColorSpace");

            default:
                throw new PdfParseException($"Image /{name} has a malformed /ColorSpace {resolved}");
        }
    }

    private static ColorSpaceInfo FromFamily(string family, string name) => family switch
    {
        "DeviceGray" or "G" or "CalGray" => ColorSpaceInfo.Gray,
        "DeviceRGB" or "RGB" or "CalRGB" => ColorSpaceInfo.Rgb,
        "DeviceCMYK" or "CMYK" => ColorSpaceInfo.Cmyk,
        _ => throw new PdfParseException($"Image /{name} uses the unsupported color space /{family}"),
    };

    private static ColorSpaceInfo FromArray(PdfArray array, string family, PdfDocument document, int depth, string name, PdfIccProfileCache iccProfiles)
    {
        switch (family)
        {
            case "DeviceGray" or "G" or "CalGray" or "DeviceRGB" or "RGB" or "CalRGB" or "DeviceCMYK" or "CMYK":
                return FromFamily(family, name);

            case "ICCBased":
                if (!array.TryGetStream(1, out PdfStream profile, document))
                {
                    throw new PdfParseException($"Image /{name}: /ICCBased color space without a profile stream");
                }

                return FromIccBased(profile, document, depth, name, iccProfiles);

            case "Indexed" or "I":
                return ParseIndexed(array, document, depth, name, iccProfiles);

            default:
                throw new PdfParseException($"Image /{name} uses the unsupported color space /{family}");
        }
    }

    /// <summary>
    /// An <c>/ICCBased</c> space (ISO 32000-1 §8.6.5.5, Table 66): the <c>/N</c> device model carrying the profile stream
    /// when the profile is usable (see <see cref="PdfIccProfileCache"/>). When it is not (corrupt, truncated, oversized,
    /// not matching <c>/N</c>), the explicit <c>/Alternate</c> space is used if it is supported and has <c>/N</c>
    /// components, else the default device space for <c>/N</c>.
    /// </summary>
    private static ColorSpaceInfo FromIccBased(PdfStream profile, PdfDocument document, int depth, string name, PdfIccProfileCache iccProfiles)
    {
        if (!profile.Dictionary.TryGetInt("N", out int n, document))
        {
            return ParseColorSpace(profile.Dictionary.Get("Alternate"), document, depth + 1, name, iccProfiles);
        }

        ColorSpaceInfo device = n switch
        {
            1 => ColorSpaceInfo.Gray,
            3 => ColorSpaceInfo.Rgb,
            4 => ColorSpaceInfo.Cmyk,
            _ => throw new PdfParseException($"Image /{name}: /ICCBased profile has an unsupported /N {n}"),
        };

        if (iccProfiles.Get(profile) is not null)
        {
            return device with { IccStream = profile };
        }

        PdfObject? alternate = profile.Dictionary.Get("Alternate", document);
        if (alternate is not (null or PdfNull))
        {
            try
            {
                ColorSpaceInfo resolved = ParseColorSpace(alternate, document, depth + 1, name, iccProfiles);
                if (resolved.Model != ColorModel.Indexed && resolved.Components == n)
                {
                    return resolved;
                }
            }
            catch (PdfParseException ex) when (!ex.IsInputFailure)
            {
                // An unsupported or malformed /Alternate: use the default device space instead.
            }
        }

        return device;
    }

    private static ColorSpaceInfo ParseIndexed(PdfArray array, PdfDocument document, int depth, string name, PdfIccProfileCache iccProfiles)
    {
        if (array.Count < 4)
        {
            throw new PdfParseException($"Image /{name}: /Indexed color space needs [/Indexed base hival lookup]");
        }

        ColorSpaceInfo baseSpace = ParseColorSpace(array[1], document, depth + 1, name, iccProfiles);
        if (baseSpace.Model == ColorModel.Indexed)
        {
            throw new PdfParseException($"Image /{name}: the base of an /Indexed color space cannot be /Indexed");
        }

        if (!array.TryGetInt(2, out int hival, document) || hival is < 0 or > 255)
        {
            throw new PdfParseException($"Image /{name}: /Indexed hival must be an integer in 0..255");
        }

        byte[] lookup = array.Get(3, document) switch
        {
            PdfString text => text.Bytes.ToArray(),
            PdfStream stream => DecodeLookupStream(stream, document, name),
            PdfObject other => throw new PdfParseException($"Image /{name}: /Indexed lookup must be a string or stream, found {other}"),
        };

        int required = (hival + 1) * baseSpace.Components;
        if (lookup.Length < required)
        {
            throw new PdfParseException($"Image /{name}: /Indexed lookup has {lookup.Length} bytes, {required} required");
        }

        return new ColorSpaceInfo(ColorModel.Indexed, 1, baseSpace, lookup, hival);
    }

    private static byte[] DecodeLookupStream(PdfStream stream, PdfDocument document, string name)
    {
        try
        {
            PdfDecodedStream decoded = document.DecodeStreamDetailed(stream, MaxLookupBytes);
            return decoded.IsFullyDecoded
                ? decoded.Data
                : throw new PdfParseException($"Image /{name}: /Indexed lookup stream uses an image codec");
        }
        catch (PdfFilterException ex) when (ex.IsLimitExceeded)
        {
            throw ex.ToLimitException($"the /Indexed lookup stream of image /{name} exceeds its decode budget");
        }
        catch (PdfFilterException ex)
        {
            throw new PdfParseException($"Image /{name}: cannot decode the /Indexed lookup stream ({ex.Message})", ex);
        }
    }

    private static PdfDecodedStream DecodeStreamData(
        PdfImageXObject image, long maxDecodedBytes, CancellationToken cancellationToken, long expectedDecodedBytes = 0)
    {
        try
        {
            return image.Decode((int)Math.Clamp(maxDecodedBytes, 1, Array.MaxLength), cancellationToken, expectedDecodedBytes);
        }
        catch (PdfFilterException ex) when (ex.IsLimitExceeded)
        {
            throw ex.ToLimitException($"image /{image.Name} exceeds its decode budget");
        }
        catch (PdfFilterException ex)
        {
            throw new PdfParseException($"Image /{image.Name}: cannot decode the image stream ({ex.Message})", ex);
        }
    }

    private static int CheckPixelBuffer(int width, int height, PixelFormat format, ImageDecodeLimits limits, string name)
    {
        long stride = format == PixelFormat.Mono1 ? (width + 7L) / 8 : (long)width * (format.GetBitsPerPixel() / 8);
        return CheckBuffer(stride * height, limits, name, "pixel buffer");
    }

    private static int CheckBuffer(long bytes, ImageDecodeLimits limits, string name, string what)
    {
        if (bytes < 0 || bytes > limits.MaxPixelBufferBytes || bytes > Array.MaxLength)
        {
            throw ImageCodecException.LimitExceeded($"PDF: image /{name} {what} of {bytes} bytes exceeds the {limits.MaxPixelBufferBytes} byte limit");
        }

        // Every buffer is checked here first, so a page prepared ahead waits when there is no room for its image.
        PageReservation.Require(bytes);
        return (int)bytes;
    }

    /// <summary>
    /// A color key <c>/Mask</c> array <c>[min1 max1 ... minN maxN]</c> (§8.9.6.4): pixels whose samples, as stored (before
    /// <c>/Decode</c> and palette lookup), all lie in their component's range are masked out. A malformed array (a wrong
    /// count, or bounds that are not integers with <c>0 ≤ min ≤ max ≤ 2^BitsPerComponent − 1</c>) is an error in strict
    /// mode and ignored in lenient mode.
    /// </summary>
    private sealed class ColorKey(PdfArray ranges, PdfImageXObject image, ImageDecodeLimits limits, PdfWarnings warnings)
    {
        /// <summary>The opacity of each pixel (0 or 255), once <see cref="Build"/> has run; null when the array was ignored.</summary>
        public RasterImage? Alpha { get; private set; }

        public void Build(ReadOnlySpan<byte> samples, SampleLayout layout)
        {
            if (ranges.Count != 2 * layout.Components || !ranges.TryGetNumbers(out double[] bounds, image.Document))
            {
                RejectMask($"Image /{image.Name}: the color key /Mask must hold {2 * layout.Components} numbers", warnings);
                return;
            }

            int maxSample = (1 << layout.BitsPerComponent) - 1;
            for (int i = 0; i < bounds.Length; i += 2)
            {
                (double min, double max) = (bounds[i], bounds[i + 1]);
                if (!(double.IsInteger(min) && double.IsInteger(max) && min >= 0 && min <= max && max <= maxSample))
                {
                    RejectMask($"Image /{image.Name}: the color key /Mask range [{min} {max}] is not an ascending pair of integers from 0 to {maxSample}", warnings);
                    return;
                }
            }

            byte[] alpha = new byte[CheckPixelBuffer(layout.Width, layout.Height, PixelFormat.Gray8, limits, image.Name + "/Mask")];
            for (int y = 0; y < layout.Height; y++)
            {
                warnings.CancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = samples.Slice(y * layout.RowBytes, layout.RowBytes);
                Span<byte> output = alpha.AsSpan(y * layout.Width, layout.Width);
                for (int x = 0; x < layout.Width; x++)
                {
                    output[x] = IsKeyed(row, x * layout.Components, layout, bounds) ? (byte)0 : (byte)255;
                }
            }

            Alpha = new RasterImage(layout.Width, layout.Height, PixelFormat.Gray8, alpha);
        }

        private static bool IsKeyed(ReadOnlySpan<byte> row, int first, SampleLayout layout, double[] bounds)
        {
            for (int c = 0; c < layout.Components; c++)
            {
                int index = first + c;
                int sample = layout.BitsPerComponent == 16
                    ? (row[index * 2] << 8) | row[(index * 2) + 1]
                    : ReadSample(row, index, layout.BitsPerComponent);
                if (!(sample >= bounds[2 * c] && sample <= bounds[(2 * c) + 1]))
                {
                    return false;
                }
            }

            return true;
        }

        private static int ReadSample(ReadOnlySpan<byte> row, int index, int bpc) => bpc switch
        {
            8 => row[index],
            16 => row[index * 2], // keep the high byte
            _ => (row[(index * bpc) >> 3] >> (8 - bpc - ((index * bpc) & 7))) & ((1 << bpc) - 1),
        };
    }

    private readonly record struct SampleLayout(int Width, int Height, int Components, int BitsPerComponent, int RowBytes);
}

/// <summary>The color models the image extractor understands.</summary>
internal enum ColorModel
{
    Gray,
    Rgb,
    Cmyk,
    Indexed,
}

/// <summary>A parsed image color space.</summary>
internal sealed record ColorSpaceInfo(ColorModel Model, int Components, ColorSpaceInfo? Base = null, byte[]? Palette = null, int HiVal = 0)
{
    /// <summary>The usable ICC profile stream of an <c>/ICCBased</c> space, or null.</summary>
    public PdfStream? IccStream { get; init; }

    public static readonly ColorSpaceInfo Gray = new(ColorModel.Gray, 1);
    public static readonly ColorSpaceInfo Rgb = new(ColorModel.Rgb, 3);
    public static readonly ColorSpaceInfo Cmyk = new(ColorModel.Cmyk, 4);
}
