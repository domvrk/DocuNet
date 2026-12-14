namespace DocuNet.Core.Codecs;

/// <summary>
/// Options controlling how a document or image stream is decoded.
/// </summary>
public sealed record DecodeOptions
{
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
    public static readonly EncodeOptions Default = new();

    /// <summary>Target DPI used when rasterizing vector pages (e.g., PDF → PNG/TIFF/JPEG).</summary>
    public double RenderDpi { get; init; } = 150.0;

    /// <summary>Lossy quality setting (1..100) for formats like JPEG.</summary>
    public int Quality { get; init; } = 90;
}
