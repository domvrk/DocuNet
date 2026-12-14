using DocuNet.Core.Documents;

namespace DocuNet.Core.Codecs;

/// <summary>
/// Explicit, Native-AOT-safe registry of format codecs supporting magic-byte format detection,
/// decoding, encoding, and format-to-format conversion.
/// </summary>
public sealed class CodecRegistry
{
    private const int HeaderSniffLength = 16;

    private readonly List<IFormatCodec> _codecs = [];
    private readonly Dictionary<DocumentFormat, IFormatCodec> _byFormat = [];
    private readonly Dictionary<string, IFormatCodec> _byExtension = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<IFormatCodec> Codecs => _codecs;

    public CodecRegistry Register(IFormatCodec codec)
    {
        ArgumentNullException.ThrowIfNull(codec);

        _codecs.Add(codec);
        _byFormat[codec.Format] = codec;

        foreach (string ext in codec.FileExtensions)
        {
            string normalized = ext.StartsWith('.') ? ext : "." + ext;
            _byExtension[normalized] = codec;
        }

        return this;
    }

    public bool TryGetCodec(DocumentFormat format, out IFormatCodec codec) =>
        _byFormat.TryGetValue(format, out codec!);

    public bool TryGetCodecByExtension(string filePathOrExtension, out IFormatCodec codec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePathOrExtension);
        string ext = Path.GetExtension(filePathOrExtension);
        if (string.IsNullOrEmpty(ext))
        {
            ext = filePathOrExtension.StartsWith('.') ? filePathOrExtension : "." + filePathOrExtension;
        }

        return _byExtension.TryGetValue(ext, out codec!);
    }

    /// <summary>Sniffs the format from leading file bytes using registered codecs.</summary>
    public DocumentFormat DetectFormat(ReadOnlySpan<byte> header)
    {
        foreach (IFormatCodec codec in _codecs)
        {
            if (codec.CanDecode(header))
            {
                return codec.Format;
            }
        }

        return DocumentFormat.Unknown;
    }

    /// <summary>
    /// Decodes a document from <paramref name="input"/> by sniffing its magic bytes.
    /// </summary>
    /// <remarks>
    /// Only the first few header bytes are read to select a codec. A seekable stream is rewound to where it
    /// started; a non-seekable stream is handed to the codec wrapped so that the sniffed bytes are replayed
    /// first. The stream is never buffered here, so each codec's own input limits apply to the whole input.
    /// </remarks>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        long startPos = input.CanSeek ? input.Position : 0;
        byte[] header = new byte[HeaderSniffLength];
        int bytesRead = ReadUpTo(input, header);
        if (input.CanSeek)
        {
            input.Position = startPos;
        }

        ReadOnlySpan<byte> headerSlice = header.AsSpan(0, bytesRead);
        foreach (IFormatCodec codec in _codecs)
        {
            if (codec.CanDecode(headerSlice))
            {
                if (input.CanSeek)
                {
                    return codec.Decode(input, options ?? DecodeOptions.Default);
                }

                using var replay = new PrefixedReadStream(header.AsMemory(0, bytesRead), input);
                return codec.Decode(replay, options ?? DecodeOptions.Default);
            }
        }

        throw new NotSupportedException("Unable to detect a registered codec for the provided input stream.");
    }

    /// <summary>Encodes a <see cref="Document"/> into the requested <paramref name="targetFormat"/>.</summary>
    public void Encode(Document document, DocumentFormat targetFormat, Stream output, EncodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(output);

        if (!_byFormat.TryGetValue(targetFormat, out IFormatCodec? codec))
        {
            throw new NotSupportedException($"No codec is registered for format '{targetFormat}'.");
        }

        if (!codec.CanEncode)
        {
            throw new NotSupportedException($"The registered codec for '{targetFormat}' does not support encoding.");
        }

        codec.Encode(document, output, options ?? EncodeOptions.Default);
    }

    /// <summary>One-step conversion from any registered readable format to any registered writable format.</summary>
    public void Convert(
        Stream input,
        Stream output,
        DocumentFormat targetFormat,
        DecodeOptions? decodeOptions = null,
        EncodeOptions? encodeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (ReferenceEquals(input, output))
        {
            throw new ArgumentException("Input and output streams must be distinct.", nameof(output));
        }

        using Document doc = Decode(input, decodeOptions);
        Encode(doc, targetFormat, output, encodeOptions);
    }

    private static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = stream.Read(buffer[totalRead..]);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
