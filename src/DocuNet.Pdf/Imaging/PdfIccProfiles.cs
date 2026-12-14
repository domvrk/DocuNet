using DocuNet.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf;

/// <summary>Locates and reads the ICC profile streams of <c>/ICCBased</c> color spaces (§8.6.5.5).</summary>
internal static class PdfIccProfiles
{
    /// <summary>
    /// Decodes a profile stream within <paramref name="maxBytes"/>, <em>strictly</em>: a truncated or corrupt Flate/LZW
    /// stream fails instead of yielding a partial profile. The profile only refines colors, so a stream that is corrupt,
    /// uses an image codec, or exceeds the budget yields null (the caller falls back to <c>/Alternate</c> or the device
    /// space) rather than an error; the decode never produces more than the budget.
    /// </summary>
    public static byte[]? ReadProfile(PdfStream stream, PdfDocument document, int maxBytes)
    {
        if (maxBytes <= 0)
        {
            return null;
        }

        try
        {
            PdfDecodedStream decoded = document.DecodeStreamStrictlyDetailed(stream, maxBytes);
            return decoded.IsFullyDecoded && decoded.Data.Length is > 0 && decoded.Data.Length <= maxBytes ? decoded.Data : null;
        }
        catch (PdfFilterException)
        {
            return null;
        }
    }

    /// <summary>The ICC color space an <c>/ICCBased</c> space with <paramref name="components"/> components needs.</summary>
    public static IccColorSpace ColorSpaceFor(int components) => components switch
    {
        1 => IccColorSpace.Gray,
        3 => IccColorSpace.Rgb,
        4 => IccColorSpace.Cmyk,
        _ => IccColorSpace.Unknown,
    };

    /// <summary>
    /// The <c>/N</c> of an <c>/ICCBased</c> profile stream, or null when absent or not 1, 3 or 4 (the values this
    /// library supports).
    /// </summary>
    public static int? ReadComponents(PdfStream stream, PdfDocument document) =>
        stream.Dictionary.TryGetInt("N", out int n, document) && n is 1 or 3 or 4 ? n : null;
}

/// <summary>
/// The ICC profiles decoded during one image extraction run or one page render, shared by PDF object (an indirect
/// profile stream resolves to one <see cref="PdfStream"/> instance, so every image and color space referencing it shares
/// one immutable array) and bounded in total by <see cref="ImageDecodeLimits.MaxTotalIccProfileBytes"/>.
/// </summary>
/// <remarks>
/// A profile is kept only when it decodes strictly within <see cref="ImageDecodeLimits.MaxIccProfileBytes"/> and the
/// remaining total budget, is structurally valid (<see cref="IccProfile.IsStructurallyValid"/>) and its color space
/// matches the stream's <c>/N</c>; otherwise the stream yields null, so callers fall back to <c>/Alternate</c> or the
/// device space. At most <see cref="MaxEntries"/> distinct streams are remembered.
/// </remarks>
internal sealed class PdfIccProfileCache(PdfDocument document, ImageDecodeLimits limits)
{
    /// <summary>The most distinct profile streams looked at per run; further ones are treated as unusable.</summary>
    public const int MaxEntries = 256;

    private readonly Dictionary<PdfStream, byte[]?> _profiles = new(ReferenceEqualityComparer.Instance);

    /// <summary>The bytes of the distinct profiles decoded so far.</summary>
    public long TotalBytes { get; private set; }

    /// <summary>The remaining cumulative ICC profile byte budget for this run.</summary>
    public long RemainingBytes => Math.Max(0, limits.MaxTotalIccProfileBytes - TotalBytes);

    /// <summary>
    /// Charges a profile that was decoded elsewhere (e.g. from a JPEG's <c>APP2</c> markers) against the total budget;
    /// false, charging nothing, when it does not fit.
    /// </summary>
    public bool TryCharge(long bytes)
    {
        if (bytes < 0 || bytes > limits.MaxTotalIccProfileBytes - TotalBytes)
        {
            return false;
        }

        TotalBytes += bytes;
        return true;
    }

    /// <summary>The validated profile of an <c>/ICCBased</c> stream, or null when it is unusable (see the remarks).</summary>
    public byte[]? Get(PdfStream stream)
    {
        if (_profiles.TryGetValue(stream, out byte[]? cached))
        {
            return cached;
        }

        if (_profiles.Count >= MaxEntries)
        {
            return null;
        }

        byte[]? profile = null;
        int budget = (int)Math.Min(limits.MaxIccProfileBytes, limits.MaxTotalIccProfileBytes - TotalBytes);
        if (PdfIccProfiles.ReadComponents(stream, document) is { } n
            && PdfIccProfiles.ReadProfile(stream, document, budget) is { } bytes
            && IccProfile.IsStructurallyValid(bytes, out IccColorSpace colorSpace)
            && colorSpace == PdfIccProfiles.ColorSpaceFor(n))
        {
            profile = bytes;
            TotalBytes += bytes.Length;
        }

        _profiles[stream] = profile;
        return profile;
    }
}
