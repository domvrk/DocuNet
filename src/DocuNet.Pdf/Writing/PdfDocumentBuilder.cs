using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Color;
using DocuNet.Imaging.Jpeg;
using DocuNet.Pdf.Objects;

namespace DocuNet.Pdf.Writing;

/// <summary>
/// Builds multi-page PDF documents in which every page shows one image at its physical size.
/// </summary>
/// <remarks>
/// <para>
/// Each page's <c>/MediaBox</c> is the image size in points (<c>pixels × 72 / DPI</c>), and its content stream simply
/// paints the image over the whole page: <c>q w 0 0 h 0 0 cm /Im0 Do Q</c>.
/// </para>
/// <para>Pixel formats are mapped losslessly:</para>
/// <list type="bullet">
///   <item><c>Rgb24</c> → <c>/DeviceRGB</c>, 8 bits per component.</item>
///   <item><c>Rgba32</c> → <c>/DeviceRGB</c> plus an <c>/SMask</c> soft-mask image holding the alpha channel.</item>
///   <item><c>Gray8</c> → <c>/DeviceGray</c>, 8 bits per component.</item>
///   <item><c>Mono1</c> → <c>/DeviceGray</c>, 1 bit per component (1 = white, as in <see cref="PixelFormat.Mono1"/>).</item>
/// </list>
/// <para>
/// An image carrying an ICC profile that matches its color family (RGB or gray) is written with an
/// <c>[/ICCBased stream]</c> color space instead (<c>/N</c> 3 or 1, device <c>/Alternate</c>). Identical profiles are
/// embedded once per document and shared by every page that uses them.
/// </para>
/// <para>
/// Images are encoded when added, so later changes to a <see cref="RasterImage"/> do not affect the document.
/// <see cref="AddJpegPage"/> embeds existing JPEG files verbatim (no recompression).
/// </para>
/// </remarks>
public sealed class PdfDocumentBuilder
{
    /// <summary>The largest JPEG <c>APP2</c> ICC profile carried into an <c>/ICCBased</c> space (255 full chunks).</summary>
    private const int MaxJpegIccProfileBytes = 255 * JpegEncoder.MaxIccChunkBytes;

    private readonly List<PageEntry> _pages = [];

    /// <summary>The document title (<c>/Title</c> in the <c>/Info</c> dictionary).</summary>
    public string? Title { get; set; }

    /// <summary>The author (<c>/Author</c>).</summary>
    public string? Author { get; set; }

    /// <summary>The subject (<c>/Subject</c>).</summary>
    public string? Subject { get; set; }

    /// <summary>The creating application (<c>/Creator</c>).</summary>
    public string? Creator { get; set; }

    /// <summary>The producing library (<c>/Producer</c>); defaults to <c>DocuNet</c>.</summary>
    public string? Producer { get; set; } = "DocuNet";

    /// <summary>An optional creation date (<c>/CreationDate</c>). Left unset by default so output is deterministic.</summary>
    public DateTimeOffset? CreationDate { get; set; }

    /// <summary>The number of pages added so far.</summary>
    public int PageCount => _pages.Count;

    /// <summary>Adds a page showing <paramref name="image"/> at its physical size (from its DPI).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The JPEG quality is outside 1..100.</exception>
    public PdfDocumentBuilder AddImagePage(RasterImage image, PdfImageEncodingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        options ??= PdfImageEncodingOptions.Default;
        if (options.Compression == PdfImageCompression.Jpeg && options.JpegQuality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.JpegQuality, "JpegQuality must be between 1 and 100.");
        }

        ImageEntry entry = image.Format switch
        {
            PixelFormat.Rgb24 => EncodeColor(image, image, options),
            PixelFormat.Gray8 => EncodeColor(image, image, options),
            PixelFormat.Mono1 => EncodeFlate(image, Pixels(image), "DeviceGray", bitsPerComponent: 1, colors: 1, options),
            PixelFormat.Rgba32 => EncodeRgba(image, options),
            _ => throw new ArgumentException($"Unsupported pixel format {image.Format}.", nameof(image)),
        };

        if (image.HasIccProfile && IccProfile.IsCompatible(image.IccProfile, image.Format))
        {
            entry = entry with { IccProfile = image.GetIccProfileBytes() };
        }

        _pages.Add(new PageEntry(PageSize(image.WidthPoints), PageSize(image.HeightPoints), entry));
        return this;
    }

    /// <summary>
    /// Adds a page showing an existing JPEG file, embedded byte-for-byte with <c>/Filter /DCTDecode</c>.
    /// </summary>
    /// <remarks>
    /// When the JPEG carries a valid ICC profile in its <c>APP2 "ICC_PROFILE"</c> markers whose color space matches its
    /// components (gray for one, RGB for three), the image's color space is <c>[/ICCBased stream]</c> with that profile
    /// (embedded once per distinct profile) instead of <c>/DeviceGray</c> or <c>/DeviceRGB</c>. The JPEG data itself is
    /// never changed.
    /// </remarks>
    /// <param name="jpegBytes">
    /// A complete baseline or extended sequential JPEG file (8-bit, 1 or 3 components; the formats
    /// <see cref="JpegCodec"/> decodes, so the page can be read back by this library).
    /// </param>
    /// <param name="dpiX">Horizontal resolution; defaults to the JFIF density, or 72 DPI.</param>
    /// <param name="dpiY">Vertical resolution; defaults to the JFIF density, or 72 DPI.</param>
    /// <exception cref="DocuNet.Imaging.ImageCodecException">The data is not a supported JPEG file.</exception>
    public PdfDocumentBuilder AddJpegPage(ReadOnlyMemory<byte> jpegBytes, double? dpiX = null, double? dpiY = null)
    {
        JpegHeaderInfo info = JpegHeaderInfo.Read(jpegBytes.Span);
        double resolvedX = dpiX ?? info.DpiX ?? 72.0;
        double resolvedY = dpiY ?? info.DpiY ?? 72.0;
        ValidateDpi(resolvedX, nameof(dpiX));
        ValidateDpi(resolvedY, nameof(dpiY));

        var entries = ImageHeader(info.Width, info.Height, info.Components == 1 ? "DeviceGray" : "DeviceRGB", bitsPerComponent: 8);
        entries.Add(new("Filter", new PdfName("DCTDecode")));

        // The JPEG's own APP2 ICC profile (read without touching the bytes, which are embedded verbatim) becomes the
        // image's /ICCBased color space when it fits the component count.
        byte[]? profile = JpegDecoder.ReadIccProfile(jpegBytes.Span, MaxJpegIccProfileBytes);
        PixelFormat format = info.Components == 1 ? PixelFormat.Gray8 : PixelFormat.Rgb24;
        var entry = new ImageEntry(entries, jpegBytes.ToArray(), SoftMask: null, profile is not null && IccProfile.IsCompatible(profile, format) ? profile : null);
        _pages.Add(new PageEntry(PageSize(info.Width * 72.0 / resolvedX), PageSize(info.Height * 72.0 / resolvedY), entry));
        return this;
    }

    /// <summary>Writes the document to <paramref name="output"/> (which need not be seekable).</summary>
    /// <exception cref="InvalidOperationException">No pages were added.</exception>
    public void Save(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_pages.Count == 0)
        {
            throw new InvalidOperationException("A PDF document needs at least one page.");
        }

        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pagesRoot = writer.Allocate();

        var kids = new List<PdfObject>(_pages.Count);
        var iccStreams = new Dictionary<string, PdfIndirectReference>(StringComparer.Ordinal);
        foreach (PageEntry page in _pages)
        {
            kids.Add(WritePage(writer, page, pagesRoot, iccStreams));
        }

        writer.WriteObject(pagesRoot, Dict(
            ("Type", new PdfName("Pages")),
            ("Kids", new PdfArray(kids)),
            ("Count", new PdfInteger(_pages.Count))));

        writer.WriteObject(catalog, Dict(("Type", new PdfName("Catalog")), ("Pages", pagesRoot)));

        PdfIndirectReference? info = BuildInfo() is { } infoDictionary ? writer.WriteObject(infoDictionary) : null;
        writer.Finish(catalog, info);
    }

    /// <summary>Returns the document as a byte array.</summary>
    public byte[] ToArray()
    {
        using var buffer = new MemoryStream();
        Save(buffer);
        return buffer.ToArray();
    }

    private static PdfIndirectReference WritePage(
        PdfWriter writer, PageEntry page, PdfIndirectReference parent, Dictionary<string, PdfIndirectReference> iccStreams)
    {
        PdfIndirectReference image = WriteImage(writer, page.Image, iccStreams);

        string width = PdfWriter.FormatReal(page.Width);
        string height = PdfWriter.FormatReal(page.Height);
        byte[] content = Encoding.ASCII.GetBytes($"q {width} 0 0 {height} 0 0 cm /Im0 Do Q\n");
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(PdfDictionary.Empty, content));

        PdfDictionary resources = Dict(
            ("XObject", Dict(("Im0", image))),
            ("ProcSet", new PdfArray(new PdfName("PDF"), new PdfName("ImageB"), new PdfName("ImageC"))));

        return writer.WriteObject(Dict(
            ("Type", new PdfName("Page")),
            ("Parent", parent),
            ("MediaBox", new PdfArray(new PdfInteger(0), new PdfInteger(0), Number(page.Width), Number(page.Height))),
            ("Resources", resources),
            ("Contents", contents)));
    }

    private static PdfIndirectReference WriteImage(PdfWriter writer, ImageEntry image, Dictionary<string, PdfIndirectReference> iccStreams)
    {
        var entries = new List<KeyValuePair<string, PdfObject>>(image.Entries);
        if (image.SoftMask is { } mask)
        {
            entries.Add(new("SMask", WriteImage(writer, mask, iccStreams)));
        }

        if (image.IccProfile is { } profile)
        {
            int index = entries.FindIndex(e => e.Key == "ColorSpace");
            entries[index] = new("ColorSpace", new PdfArray(new PdfName("ICCBased"), WriteIccProfile(writer, profile, iccStreams)));
        }

        return writer.WriteObject(new PdfStream(new PdfDictionary(entries), image.Data));
    }

    /// <summary>
    /// Writes an ICC profile as a Flate-compressed <c>/ICCBased</c> stream (§8.6.5.5) with <c>/N</c> and a device
    /// <c>/Alternate</c>, once per distinct profile (keyed by SHA-256): pages sharing a profile reference one stream.
    /// </summary>
    private static PdfIndirectReference WriteIccProfile(PdfWriter writer, byte[] profile, Dictionary<string, PdfIndirectReference> iccStreams)
    {
        string key = Convert.ToHexString(SHA256.HashData(profile));
        if (iccStreams.TryGetValue(key, out PdfIndirectReference? existing))
        {
            return existing;
        }

        bool gray = IccProfile.ReadColorSpace(profile) == IccColorSpace.Gray;
        PdfDictionary dictionary = Dict(
            ("N", new PdfInteger(gray ? 1 : 3)),
            ("Alternate", new PdfName(gray ? "DeviceGray" : "DeviceRGB")),
            ("Filter", new PdfName("FlateDecode")));

        PdfIndirectReference reference = writer.WriteObject(new PdfStream(dictionary, ZlibCompress(profile, CompressionLevel.Optimal)));
        iccStreams[key] = reference;
        return reference;
    }

    private PdfDictionary? BuildInfo()
    {
        var entries = new List<KeyValuePair<string, PdfObject>>();
        AddText(entries, "Title", Title);
        AddText(entries, "Author", Author);
        AddText(entries, "Subject", Subject);
        AddText(entries, "Creator", Creator);
        AddText(entries, "Producer", Producer);
        if (CreationDate is { } date)
        {
            entries.Add(new("CreationDate", new PdfString(Encoding.ASCII.GetBytes(FormatDate(date)))));
        }

        return entries.Count == 0 ? null : new PdfDictionary(entries);
    }

    /// <summary>Formats a PDF date string (§7.9.4), e.g. <c>D:20240131235959+01'00'</c>.</summary>
    internal static string FormatDate(DateTimeOffset date)
    {
        TimeSpan offset = date.Offset;
        string zone = "Z";
        if (offset != TimeSpan.Zero)
        {
            char sign = offset < TimeSpan.Zero ? '-' : '+';
            zone = string.Create(CultureInfo.InvariantCulture, $"{sign}{Math.Abs(offset.Hours):D2}'{Math.Abs(offset.Minutes):D2}'");
        }

        return "D:" + date.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + zone;
    }

    /// <summary>
    /// Encodes a PDF "text string" (§7.9.2.2): printable ASCII as-is, anything else as UTF-16BE with a byte-order mark.
    /// </summary>
    internal static PdfString TextString(string text)
    {
        bool ascii = text.All(c => c is >= ' ' and <= '~');
        if (ascii)
        {
            return new PdfString(Encoding.ASCII.GetBytes(text));
        }

        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        byte[] bytes = new byte[utf16.Length + 2];
        bytes[0] = 0xFE;
        bytes[1] = 0xFF;
        utf16.CopyTo(bytes, 2);
        return new PdfString(bytes);
    }

    private static void AddText(List<KeyValuePair<string, PdfObject>> entries, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            entries.Add(new(key, TextString(value)));
        }
    }

    private static ImageEntry EncodeColor(RasterImage source, RasterImage colorImage, PdfImageEncodingOptions options)
    {
        bool gray = colorImage.Format == PixelFormat.Gray8;
        string colorSpace = gray ? "DeviceGray" : "DeviceRGB";
        if (options.Compression == PdfImageCompression.Jpeg)
        {
            using var jpeg = new MemoryStream();
            // The profile goes into an /ICCBased color space, so it is not duplicated in APP2 markers of the JPEG data.
            new JpegCodec().Encode(
                Document.FromRaster(colorImage.WithIccProfileSharingBuffer(null)),
                jpeg,
                new EncodeOptions { Quality = options.JpegQuality });

            var entries = ImageHeader(source.Width, source.Height, colorSpace, bitsPerComponent: 8);
            entries.Add(new("Filter", new PdfName("DCTDecode")));
            return new ImageEntry(entries, jpeg.ToArray(), SoftMask: null);
        }

        return EncodeFlate(source, Pixels(colorImage), colorSpace, bitsPerComponent: 8, colors: gray ? 1 : 3, options);
    }

    private static ImageEntry EncodeRgba(RasterImage image, PdfImageEncodingOptions options)
    {
        int pixels = image.Width * image.Height;
        byte[] rgb = new byte[checked(pixels * 3)];
        byte[] alpha = new byte[pixels];
        ReadOnlySpan<byte> source = image.ReadOnlyData;
        for (int i = 0; i < pixels; i++)
        {
            int s = i * 4;
            int d = i * 3;
            rgb[d] = source[s];
            rgb[d + 1] = source[s + 1];
            rgb[d + 2] = source[s + 2];
            alpha[i] = source[s + 3];
        }

        var colorImage = new RasterImage(image.Width, image.Height, PixelFormat.Rgb24, rgb, image.DpiX, image.DpiY);
        ImageEntry color = EncodeColor(image, colorImage, options);

        // The alpha channel is always lossless: JPEG artefacts in a mask would show as halos.
        ImageEntry softMask = EncodeFlate(image, alpha, "DeviceGray", bitsPerComponent: 8, colors: 1, options);
        return color with { SoftMask = softMask };
    }

    private static ImageEntry EncodeFlate(
        RasterImage image,
        ReadOnlySpan<byte> samples,
        string colorSpace,
        int bitsPerComponent,
        int colors,
        PdfImageEncodingOptions options)
    {
        var entries = ImageHeader(image.Width, image.Height, colorSpace, bitsPerComponent);
        entries.Add(new("Filter", new PdfName("FlateDecode")));

        int rowBytes = (int)((((long)image.Width * colors * bitsPerComponent) + 7) / 8);
        byte[] data;
        if (options.UsePngPredictor)
        {
            data = ZlibCompress(ApplyPngUpPredictor(samples, rowBytes, image.Height), options.FlateLevel);
            entries.Add(new("DecodeParms", Dict(
                ("Predictor", new PdfInteger(12)),
                ("Colors", new PdfInteger(colors)),
                ("BitsPerComponent", new PdfInteger(bitsPerComponent)),
                ("Columns", new PdfInteger(image.Width)))));
        }
        else
        {
            data = ZlibCompress(samples[..(rowBytes * image.Height)], options.FlateLevel);
        }

        return new ImageEntry(entries, data, SoftMask: null);
    }

    /// <summary>Prefixes every row with PNG filter type 2 ("Up") and stores each byte as the difference to the byte above.</summary>
    private static byte[] ApplyPngUpPredictor(ReadOnlySpan<byte> samples, int rowBytes, int height)
    {
        byte[] output = new byte[checked((rowBytes + 1) * height)];
        for (int y = 0; y < height; y++)
        {
            int outRow = y * (rowBytes + 1);
            output[outRow] = 2;
            ReadOnlySpan<byte> row = samples.Slice(y * rowBytes, rowBytes);
            if (y == 0)
            {
                row.CopyTo(output.AsSpan(outRow + 1));
                continue;
            }

            ReadOnlySpan<byte> above = samples.Slice((y - 1) * rowBytes, rowBytes);
            for (int x = 0; x < rowBytes; x++)
            {
                output[outRow + 1 + x] = (byte)(row[x] - above[x]);
            }
        }

        return output;
    }

    private static byte[] ZlibCompress(ReadOnlySpan<byte> data, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static ReadOnlySpan<byte> Pixels(RasterImage image) => image.ReadOnlyData[..(image.Stride * image.Height)];

    private static List<KeyValuePair<string, PdfObject>> ImageHeader(int width, int height, string colorSpace, int bitsPerComponent) =>
    [
        new("Type", new PdfName("XObject")),
        new("Subtype", new PdfName("Image")),
        new("Width", new PdfInteger(width)),
        new("Height", new PdfInteger(height)),
        new("ColorSpace", new PdfName(colorSpace)),
        new("BitsPerComponent", new PdfInteger(bitsPerComponent)),
    ];

    /// <summary>
    /// Validates a page dimension: it must be finite and positive, and still positive once written with
    /// <see cref="PdfWriter.FormatReal"/> (an extreme DPI can make it round to a zero-area <c>/MediaBox</c>).
    /// </summary>
    private static double PageSize(double points)
    {
        if (!double.IsFinite(points) || points <= 0)
        {
            throw new ArgumentException($"Invalid page dimension {points} points.");
        }

        string written;
        try
        {
            written = PdfWriter.FormatReal(points);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new ArgumentException($"Invalid page dimension {points} points.", ex);
        }

        if (double.Parse(written, CultureInfo.InvariantCulture) <= 0)
        {
            throw new ArgumentException($"The page dimension {points} points is too small to be written (check the image DPI).");
        }

        return points;
    }

    private static void ValidateDpi(double dpi, string paramName)
    {
        if (!double.IsFinite(dpi) || dpi <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, dpi, "DPI must be a positive, finite number.");
        }
    }

    /// <summary>An integer object for whole numbers, a real otherwise.</summary>
    private static PdfObject Number(double value) =>
        double.IsInteger(value) && Math.Abs(value) < int.MaxValue ? new PdfInteger((long)value) : new PdfReal(value);

    private static PdfDictionary Dict(params ReadOnlySpan<(string Key, PdfObject Value)> entries)
    {
        var list = new List<KeyValuePair<string, PdfObject>>(entries.Length);
        foreach ((string key, PdfObject value) in entries)
        {
            list.Add(new(key, value));
        }

        return new PdfDictionary(list);
    }

    /// <param name="Entries">The image dictionary entries (with a device <c>/ColorSpace</c>).</param>
    /// <param name="Data">The encoded samples.</param>
    /// <param name="SoftMask">The alpha channel as a soft-mask image, or null.</param>
    /// <param name="IccProfile">An ICC profile replacing the device color space with <c>/ICCBased</c>, or null.</param>
    private sealed record ImageEntry(
        IReadOnlyList<KeyValuePair<string, PdfObject>> Entries, byte[] Data, ImageEntry? SoftMask, byte[]? IccProfile = null);

    private sealed record PageEntry(double Width, double Height, ImageEntry Image);
}
