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

    /// <summary>Largest accepted encoded input, in bytes.</summary>
    public long MaxInputBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Largest number of pages (TIFF IFDs) followed in one file.</summary>
    public int MaxPages { get; init; } = 10_000;
}
