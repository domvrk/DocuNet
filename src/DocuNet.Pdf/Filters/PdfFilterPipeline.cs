using System.Collections.Frozen;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Filters;

/// <summary>
/// Decodes stream data by applying the filters named in <c>/Filter</c> in order (§7.4).
/// </summary>
/// <remarks>
/// <para>
/// <c>/Filter</c> is either one name (<c>/FlateDecode</c>) or an array applied left to right
/// (<c>[/ASCII85Decode /FlateDecode]</c> means: first undo ASCII85, then inflate). <c>/DecodeParms</c> is
/// either one dictionary or an array parallel to <c>/Filter</c> (with <c>null</c> for "no parameters").
/// </para>
/// <para>
/// Filters are registered explicitly — no reflection — so the pipeline is trimming- and Native-AOT-safe.
/// Image codecs (<c>/DCTDecode</c>, <c>/JPXDecode</c>, <c>/CCITTFaxDecode</c>, <c>/JBIG2Decode</c>) are
/// deliberately <em>not</em> applied: decoding stops in front of them, see <see cref="PdfDecodedStream"/>.
/// </para>
/// </remarks>
public sealed class PdfFilterPipeline
{
    /// <summary>Filters whose output is an image, handled by image decoders rather than this pipeline.</summary>
    public static FrozenSet<string> ImageCodecFilters { get; } =
        FrozenSet.Create(StringComparer.Ordinal, "DCTDecode", "JPXDecode", "CCITTFaxDecode", "JBIG2Decode");

    // Abbreviated names are only legal in inline images, but some writers use them in streams too (Table 94).
    private static readonly FrozenDictionary<string, string> Abbreviations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AHx"] = "ASCIIHexDecode",
        ["A85"] = "ASCII85Decode",
        ["LZW"] = "LZWDecode",
        ["Fl"] = "FlateDecode",
        ["RL"] = "RunLengthDecode",
        ["CCF"] = "CCITTFaxDecode",
        ["DCT"] = "DCTDecode",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>The default per-stream output budget: 64 MiB.</summary>
    public const int DefaultMaxDecodedStreamBytes = 64 * 1024 * 1024;

    private readonly FrozenDictionary<string, IPdfStreamFilter> _filters;
    private readonly int _maxDecodedStreamBytes = DefaultMaxDecodedStreamBytes;
    private readonly bool _hasExplicitBudget;

    /// <summary>Creates a pipeline from an explicit set of filters.</summary>
    public PdfFilterPipeline(IEnumerable<IPdfStreamFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);
        _filters = filters.ToFrozenDictionary(f => f.Name, StringComparer.Ordinal);
    }

    /// <summary>A pipeline with every built-in general-purpose filter.</summary>
    public static PdfFilterPipeline Default { get; } = new(
    [
        new FlateDecodeFilter(),
        new AsciiHexDecodeFilter(),
        new Ascii85DecodeFilter(),
        new LzwDecodeFilter(),
        new RunLengthDecodeFilter(),
    ]);

    /// <summary>True when no filter is the application's.</summary>
    internal bool HasOnlyBuiltInFilters => _filters.Values.All(filter =>
        filter is FlateDecodeFilter or AsciiHexDecodeFilter or Ascii85DecodeFilter or LzwDecodeFilter or RunLengthDecodeFilter);

    /// <summary>
    /// The largest number of bytes any single filter step may produce for one stream (default 64 MiB). Exceeding it
    /// throws <see cref="PdfFilterException"/>, which protects against decompression bombs.
    /// </summary>
    /// <remarks>
    /// When set explicitly, it is a hard cap for every stream of the document: image, palette, font and form streams
    /// decoded with their own (size-derived) budget never exceed it. Left at the default, an image's own budget, which
    /// is bounded by <see cref="DocuNet.Imaging.ImageDecodeLimits.MaxPixelBufferBytes"/>, may go beyond 64 MiB.
    /// </remarks>
    public int MaxDecodedStreamBytes
    {
        get => _maxDecodedStreamBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxDecodedStreamBytes = value;
            _hasExplicitBudget = true;
        }
    }

    /// <summary>Returns the canonical filter name for a possibly abbreviated one (<c>Fl</c> → <c>FlateDecode</c>).</summary>
    public static string CanonicalName(string name) => Abbreviations.TryGetValue(name, out string? full) ? full : name;

    /// <summary>
    /// Reads the normalised filter chain of a stream dictionary: <c>/Filter</c> paired with <c>/DecodeParms</c>.
    /// </summary>
    /// <exception cref="PdfFilterException"><c>/Filter</c> is neither a name, an array of names, nor null.</exception>
    public static IReadOnlyList<PdfFilterStep> GetFilters(PdfDictionary streamDictionary, IPdfObjectResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(streamDictionary);
        PdfObject? filter = streamDictionary.Get("Filter", resolver);
        PdfObject? parms = streamDictionary.Get("DecodeParms", resolver) ?? streamDictionary.Get("DP", resolver);

        switch (filter)
        {
            case PdfName name:
                return [new PdfFilterStep(CanonicalName(name.Value), ParmsAt(parms, 0, resolver))];

            case PdfArray array:
                var steps = new List<PdfFilterStep>(array.Count);
                for (int i = 0; i < array.Count; i++)
                {
                    if (!array.TryGetName(i, out PdfName filterName, resolver))
                    {
                        throw new PdfFilterException($"/Filter array element {i} is not a name");
                    }

                    steps.Add(new PdfFilterStep(CanonicalName(filterName.Value), ParmsAt(parms, i, resolver)));
                }

                return steps;

            case null or PdfNull:
                return []; // no /Filter: the data is stored as-is

            default:
                throw new PdfFilterException($"/Filter must be a name or an array of names, found {filter}");
        }
    }

    /// <summary>Decodes a stream's raw bytes, stopping in front of image codec filters.</summary>
    /// <remarks>Decoding is lenient: a damaged compressed tail yields the data recovered before the damage.</remarks>
    /// <exception cref="PdfFilterException">A filter is unsupported, the data is corrupt, or it exceeds the budget.</exception>
    public PdfDecodedStream Decode(PdfStream stream, IPdfObjectResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Decode(stream.RawData, GetFilters(stream.Dictionary, resolver));
    }

    /// <summary>Applies <paramref name="filters"/> in order, stopping in front of image codec filters.</summary>
    /// <exception cref="PdfFilterException">A filter is unsupported, the data is corrupt, or it exceeds the budget.</exception>
    public PdfDecodedStream Decode(ReadOnlyMemory<byte> data, IReadOnlyList<PdfFilterStep> filters) =>
        Decode(data, filters, strict: false, _maxDecodedStreamBytes);

    /// <summary>
    /// Like <see cref="Decode(PdfStream, IPdfObjectResolver?)"/>, but with a caller-chosen per-step output budget
    /// (used for image data, whose expected size is known from the image dictionary).
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolver">Resolves indirect filter entries.</param>
    /// <param name="maxDecodedBytes">The most bytes a filter step may output.</param>
    /// <param name="meter">A budget shared with other decodes, if any.</param>
    /// <param name="expectedDecodedBytes">The size of the fully decoded data if known, otherwise 0; only sizes buffers.</param>
    internal PdfDecodedStream Decode(
        PdfStream stream, IPdfObjectResolver? resolver, int maxDecodedBytes, PdfDecodeMeter? meter = null, long expectedDecodedBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Decode(stream.RawData, GetFilters(stream.Dictionary, resolver), strict: false, maxDecodedBytes, meter, expectedDecodedBytes: expectedDecodedBytes);
    }

    /// <summary>
    /// Like <see cref="Decode(PdfStream, IPdfObjectResolver?, int, PdfDecodeMeter?, long)"/>, but rejects damaged data instead of keeping a
    /// partial result (lenient readers use it to detect, and report, damage they then recover from).
    /// </summary>
    internal PdfDecodedStream DecodeStrictly(PdfStream stream, IPdfObjectResolver? resolver, int maxDecodedBytes, PdfDecodeMeter? meter = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Decode(stream.RawData, GetFilters(stream.Dictionary, resolver), strict: true, maxDecodedBytes, meter);
    }

    private PdfDecodedStream Decode(
        ReadOnlyMemory<byte> data, IReadOnlyList<PdfFilterStep> filters, bool strict, int maxDecodedBytes, PdfDecodeMeter? meter = null,
        bool tolerateChecksum = false, long expectedDecodedBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(filters);

        // A caller-chosen budget may only tighten an explicitly configured document-wide cap, never widen it.
        var context = new PdfFilterContext(_hasExplicitBudget ? Math.Min(maxDecodedBytes, _maxDecodedStreamBytes) : maxDecodedBytes, strict)
        {
            Meter = meter,
            TolerateChecksum = tolerateChecksum,
        };
        ReadOnlyMemory<byte> current = data;
        byte[]? decoded = null; // the latest filter output, reused to avoid a final copy

        for (int i = 0; i < filters.Count; i++)
        {
            PdfFilterStep step = filters[i];
            if (ImageCodecFilters.Contains(step.Name))
            {
                if (decoded is null)
                {
                    context.EnsureWithinBudget(current.Length, step.Name);
                }

                return new PdfDecodedStream(decoded ?? current.ToArray(), [.. filters.Skip(i)]);
            }

            // /Crypt with the Identity crypt filter (the only one usable without decryption) is a no-op.
            if (step.Name == "Crypt")
            {
                if (step.DecodeParms is { } cryptParms && cryptParms.TryGetValue("Name", out PdfObject? cryptName)
                    && !(cryptName is PdfName name && name.Is("Identity")))
                {
                    throw new PdfFilterException($"Unsupported crypt filter {cryptName}: the stream is encrypted");
                }

                continue;
            }

            if (!_filters.TryGetValue(step.Name, out IPdfStreamFilter? filter))
            {
                throw new PdfFilterException($"Unsupported stream filter /{step.Name}");
            }

            long metered = meter?.Used ?? 0;

            // The expected size is that of the last step's output; what earlier steps produce is unknown.
            decoded = filter.Decode(
                current, step.DecodeParms, i == filters.Count - 1 ? context with { ExpectedDecodedBytes = expectedDecodedBytes } : context);
            if (meter is not null && meter.Used == metered)
            {
                meter.Charge(decoded.Length); // a filter that does not count its own output (e.g. a caller's)
            }

            current = decoded;
        }

        if (decoded is null)
        {
            context.EnsureWithinBudget(current.Length, "raw");
            meter?.Charge(current.Length);
        }

        return new PdfDecodedStream(decoded ?? current.ToArray(), []);
    }

    /// <summary>
    /// Decodes a <em>structural</em> stream (cross-reference or object stream) strictly: corrupt data is never
    /// partially accepted, and image codec filters, which cannot produce PDF syntax, are rejected.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolver">Resolves indirect filter entries.</param>
    /// <param name="meter">The document's total budget for structural streams, if any.</param>
    /// <param name="tolerateChecksum">
    /// True to accept Flate data that is complete but has a wrong or missing Adler-32 checksum, noting it in
    /// <paramref name="meter"/>. Anything else that is wrong with the data is still rejected.
    /// </param>
    /// <exception cref="PdfFilterException">The stream cannot be decoded completely and cleanly, or exceeds a budget.</exception>
    internal byte[] DecodeStructural(PdfStream stream, IPdfObjectResolver? resolver, PdfDecodeMeter? meter, bool tolerateChecksum = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        IReadOnlyList<PdfFilterStep> filters = GetFilters(stream.Dictionary, resolver);
        PdfDecodedStream DecodeNow() => Decode(stream.RawData, filters, strict: true, _maxDecodedStreamBytes, meter, tolerateChecksum);

        // Only a caller's filters are worth remembering; the built-in ones are simply run again.
        PdfDecodedStream decoded = meter?.Memo is { } memo && !AllocatesDecodedData(filters)
            ? memo.GetOrDecode(stream.RawData, filters, tolerateChecksum, meter, DecodeNow)
            : DecodeNow();
        if (!decoded.IsFullyDecoded)
        {
            throw new PdfFilterException($"A structural stream cannot use the image filter /{decoded.RemainingFilters[0].Name}");
        }

        return decoded.Data;
    }

    /// <inheritdoc cref="DecodeStructural(PdfStream, IPdfObjectResolver?, PdfDecodeMeter?, bool)"/>
    public byte[] DecodeStructural(PdfStream stream, IPdfObjectResolver? resolver = null) => DecodeStructural(stream, resolver, meter: null);

    /// <summary>
    /// True when data decoded with <paramref name="filters"/> is always a new array that nothing else refers to: the
    /// built-in filters allocate their output, and unfiltered data is copied. A caller's own filter (which may use a
    /// built-in name) could keep, or have borrowed, the array it returns.
    /// </summary>
    internal bool AllocatesDecodedData(IReadOnlyList<PdfFilterStep> filters) =>
        filters.All(step => step.Name == "Crypt" || (_filters.TryGetValue(step.Name, out IPdfStreamFilter? filter)
            && filter is FlateDecodeFilter or AsciiHexDecodeFilter or Ascii85DecodeFilter or LzwDecodeFilter or RunLengthDecodeFilter));

    private static PdfDictionary? ParmsAt(PdfObject? parms, int index, IPdfObjectResolver? resolver) => parms switch
    {
        PdfDictionary dictionary when index == 0 => dictionary,
        PdfArray array when array.TryGetDictionary(index, out PdfDictionary dictionary, resolver) => dictionary,
        _ => null,
    };
}
