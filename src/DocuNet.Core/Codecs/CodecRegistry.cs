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
    /// Non-seekable streams are buffered automatically so random-access formats (PDF, TIFF) work seamlessly.
    /// </summary>
    public Document Decode(Stream input, DecodeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        Stream seekable = EnsureSeekable(input, out bool ownsStream);
        try
        {
            long startPos = seekable.Position;
            Span<byte> header = stackalloc byte[HeaderSniffLength];
            int bytesRead = ReadUpTo(seekable, header);
            seekable.Position = startPos;

            ReadOnlySpan<byte> headerSlice = header[..bytesRead];
            foreach (IFormatCodec codec in _codecs)
            {
                if (codec.CanDecode(headerSlice))
                {
                    return codec.Decode(seekable, options ?? DecodeOptions.Default);
                }
            }

            throw new NotSupportedException("Unable to detect a registered codec for the provided input stream.");
        }
        finally
        {
            if (ownsStream)
            {
                seekable.Dispose();
            }
        }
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
        Document doc = Decode(input, decodeOptions);
        Encode(doc, targetFormat, output, encodeOptions);
    }

    private static Stream EnsureSeekable(Stream input, out bool ownsStream)
    {
        if (input.CanSeek)
        {
            ownsStream = false;
            return input;
        }

        var buffer = new MemoryStream();
        input.CopyTo(buffer);
        buffer.Position = 0;
        ownsStream = true;
        return buffer;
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
