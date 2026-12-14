using DocuNet.Core.Documents;

namespace DocuNet.Core.Codecs;

/// <summary>
/// Contract implemented by every file format codec (PDF, PNG, JPEG, TIFF, etc.).
/// Codecs are registered explicitly in <see cref="CodecRegistry"/> so everything
/// remains 100% Native AOT compatible with zero reflection.
/// </summary>
public interface IFormatCodec
{
    DocumentFormat Format { get; }

    /// <summary>Canonical lowercase file extensions (including leading dot, e.g. ".pdf", ".tif", ".tiff").</summary>
    IReadOnlyList<string> FileExtensions { get; }

    bool CanEncode { get; }

    /// <summary>
    /// Fast magic-byte signature check against the first few bytes of a file/stream.
    /// </summary>
    bool CanDecode(ReadOnlySpan<byte> header);

    Document Decode(Stream input, DecodeOptions? options = null);

    void Encode(Document document, Stream output, EncodeOptions? options = null);
}
