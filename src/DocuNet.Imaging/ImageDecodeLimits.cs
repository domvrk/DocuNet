namespace DocuNet.Imaging;

/// <summary>
/// Resource budgets enforced by every image decoder, protecting against decompression bombs,
/// out-of-memory conditions and integer overflows caused by hostile files.
/// </summary>
/// <remarks>
/// Every limit is checked <em>before</em> the corresponding buffer is allocated, so a tiny file that
/// claims to be a 100000 x 100000 image is rejected without allocating anything.
/// </remarks>
public sealed record ImageDecodeLimits
{
    /// <summary>The default limits: 64K x 64K pixels, 128 MiB per buffer, 512 MiB per document, 256 MiB input.</summary>
    public static readonly ImageDecodeLimits Default = new();

    /// <summary>Largest accepted image width in pixels.</summary>
    public int MaxWidth { get; init; } = 65_535;

    /// <summary>Largest accepted image height in pixels.</summary>
    public int MaxHeight { get; init; } = 65_535;

    /// <summary>
    /// Largest single decoded buffer in bytes: both the final pixel buffer and any intermediate
    /// buffer (e.g. decompressed scanlines, JPEG component planes) must fit in this budget.
    /// </summary>
    public long MaxPixelBufferBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Largest total of all decoded page buffers in one document (multi-page TIFF).</summary>
    public long MaxTotalPixelBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>
    /// Largest accepted encoded input, in bytes (zero accepts only empty inputs). Inputs that are buffered whole (PNG,
    /// JPEG, BMP) are further limited to <see cref="Array.MaxLength"/> bytes.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long MaxInputBytes
    {
        get => _maxInputBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxInputBytes = value;
        }
    }

    /// <summary>Largest number of pages (TIFF IFDs) followed in one file.</summary>
    public int MaxPages { get; init; } = 10_000;

    /// <summary>
    /// Largest embedded ICC color profile accepted, in bytes (after decompression); defaults to 4 MiB. A larger
    /// profile is ignored (the image decodes without it), and nothing beyond this budget is ever allocated for it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxIccProfileBytes
    {
        get => _maxIccProfileBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxIccProfileBytes = value;
        }
    }

    /// <summary>
    /// Largest total of the distinct embedded ICC profiles decoded for one document, in bytes; defaults to 16 MiB. It
    /// bounds a multi-page TIFF, a PDF image extraction run and a PDF page render, so many distinct profiles cannot add
    /// up beyond it: a profile that would exceed the budget is ignored (the image decodes without it). A profile shared
    /// by several pages or images is decoded and charged once.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public long MaxTotalIccProfileBytes
    {
        get => _maxTotalIccProfileBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxTotalIccProfileBytes = value;
        }
    }

    private readonly long _maxInputBytes = 256L * 1024 * 1024;
    private readonly int _maxIccProfileBytes = 4 * 1024 * 1024;
    private readonly long _maxTotalIccProfileBytes = 16L * 1024 * 1024;
}
