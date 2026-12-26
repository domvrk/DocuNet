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
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxWidth
    {
        get => _maxWidth;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxWidth = value;
        }
    }

    /// <summary>Largest accepted image height in pixels.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxHeight
    {
        get => _maxHeight;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxHeight = value;
        }
    }

    /// <summary>
    /// Largest single decoded buffer in bytes: both the final pixel buffer and any intermediate
    /// buffer (e.g. decompressed scanlines, JPEG component planes) must fit in this budget.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public long MaxPixelBufferBytes
    {
        get => _maxPixelBufferBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxPixelBufferBytes = value;
        }
    }

    /// <summary>
    /// Largest total pixel-buffer bytes allowed for a single decoded or rendered page (across all buffers allocated
    /// while rendering or extracting images from a PDF page, or the decoded buffer of a single TIFF page), in bytes;
    /// defaults to 512 MiB.
    /// </summary>
    /// <remarks>
    /// Because multi-page TIFF and PDF pages are decoded lazily and released after use, this budget is enforced per page
    /// rather than summed across every page in a document, so large multi-page scans stream with memory bounded by one
    /// page (or a few smaller ones, where the pages of a PDF are written to a multi-page format). Total page count is bounded separately by <see cref="MaxPages"/>.
    /// The frames of a GIF build on each other and are all decoded at once, so for a GIF the budget covers the pixel
    /// buffers of all returned pages together (use <see cref="Core.Codecs.DecodeOptions.PageCount"/> to decode fewer),
    /// plus whatever the frames decoded for them have beyond the size of the canvas.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public long MaxTotalPixelBytes
    {
        get => _maxTotalPixelBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxTotalPixelBytes = value;
        }
    }

    /// <summary>
    /// Largest accepted encoded input, in bytes (zero accepts only empty inputs). Inputs that are buffered whole (PNG,
    /// JPEG, BMP, GIF) are further limited to <see cref="Array.MaxLength"/> bytes.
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

    /// <summary>Largest number of pages (TIFF IFDs, GIF frames, PDF pages) followed in one file.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public int MaxPages
    {
        get => _maxPages;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxPages = value;
        }
    }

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

    /// <summary>
    /// Largest embedded EXIF profile kept, in bytes (after decompression); defaults to 4 MiB. A larger profile is ignored
    /// (the image decodes without it, and so without an EXIF orientation), and nothing beyond this budget is ever
    /// allocated for it. Zero ignores every EXIF profile.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxExifProfileBytes
    {
        get => _maxExifProfileBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxExifProfileBytes = value;
        }
    }

    /// <summary>
    /// Largest embedded XMP packet kept, in bytes (after decompression); defaults to 4 MiB. A larger packet is ignored
    /// (the image decodes without it), and nothing beyond this budget is ever allocated for it. Zero ignores every XMP
    /// packet.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxXmpProfileBytes
    {
        get => _maxXmpProfileBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxXmpProfileBytes = value;
        }
    }

    private readonly int _maxWidth = 65_535;
    private readonly int _maxHeight = 65_535;
    private readonly long _maxPixelBufferBytes = 128L * 1024 * 1024;
    private readonly long _maxTotalPixelBytes = 512L * 1024 * 1024;
    private readonly int _maxPages = 10_000;
    private readonly long _maxInputBytes = 256L * 1024 * 1024;
    private readonly int _maxIccProfileBytes = 4 * 1024 * 1024;
    private readonly long _maxTotalIccProfileBytes = 16L * 1024 * 1024;
    private readonly int _maxExifProfileBytes = 4 * 1024 * 1024;
    private readonly int _maxXmpProfileBytes = 4 * 1024 * 1024;
}
