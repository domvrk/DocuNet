using DocuNet.Core.Internal;

namespace DocuNet.Core.Codecs;

/// <summary>
/// Options controlling how a document or image stream is decoded.
/// </summary>
public sealed record DecodeOptions
{
    /// <summary>The default options: decode every page.</summary>
    public static readonly DecodeOptions Default = new();

    /// <summary>Optional 0-based page range to decode (null means all pages).</summary>
    public int? StartPage { get; init; }

    /// <summary>Optional maximum number of pages to decode (null means all remaining pages).</summary>
    public int? PageCount { get; init; }
}

/// <summary>
/// Options controlling how a <see cref="Documents.Document"/> is encoded to a target format.
/// </summary>
public sealed record EncodeOptions
{
    /// <summary>The default options: 150 DPI for vector pages and the codec's own lossy quality.</summary>
    public static readonly EncodeOptions Default = new();

    private readonly double _renderDpi = 150.0;
    private readonly int? _quality;

    /// <summary>Target DPI used when rasterizing vector pages (e.g., PDF → PNG/TIFF/JPEG); default 150.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a finite number greater than zero.</exception>
    public double RenderDpi
    {
        get => _renderDpi;
        init => _renderDpi = Guard.ThrowIfNotFinitePositive(value);
    }

    /// <summary>
    /// Lossy quality (1..100) for formats like JPEG, or null (the default) to use the codec's own configured quality
    /// (90 for the built-in JPEG codec, the configured <c>JpegQuality</c> for a PDF codec that writes JPEG images).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside 1..100.</exception>
    public int? Quality
    {
        get => _quality;
        init
        {
            if (value is { } quality)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(quality, 1);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(quality, 100);
            }

            _quality = value;
        }
    }
}
