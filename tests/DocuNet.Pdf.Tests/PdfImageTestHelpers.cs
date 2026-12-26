using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;

namespace DocuNet.Pdf.Tests;

/// <summary>Helpers for building synthetic image PDFs and comparing rasters.</summary>
internal static class PdfImageTestHelpers
{
    public static PdfName N(string value) => new(value);

    public static PdfInteger I(long value) => new(value);

    public static PdfArray A(params PdfObject[] items) => new(items);

    public static PdfDictionary D(params (string Key, PdfObject Value)[] entries) =>
        new(entries.Select(e => new KeyValuePair<string, PdfObject>(e.Key, e.Value)));

    /// <summary>The usual header of an image XObject dictionary.</summary>
    public static List<(string Key, PdfObject Value)> ImageHeader(int width, int height, PdfObject colorSpace, int bpc) =>
    [
        ("Type", N("XObject")),
        ("Subtype", N("Image")),
        ("Width", I(width)),
        ("Height", I(height)),
        ("ColorSpace", colorSpace),
        ("BitsPerComponent", I(bpc)),
    ];

    /// <summary>
    /// Writes a one-page PDF whose page draws the image XObject returned by <paramref name="writeImage"/> as
    /// <c>/Im0</c> over a 100 × 100 point page.
    /// </summary>
    public static byte[] ImagePdfBytes(
        Func<PdfWriter, PdfIndirectReference> writeImage,
        string content = "q 100 0 0 100 0 0 cm /Im0 Do Q",
        params (string Key, PdfObject Value)[] extraPageEntries)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        PdfIndirectReference image = writeImage(writer);
        PdfIndirectReference contents = writer.WriteObject(new PdfStream(PdfDictionary.Empty, TestHelpers.Latin1(content)));
        PdfIndirectReference page = writer.WriteObject(D(
        [
            ("Type", N("Page")),
            ("Parent", pages),
            ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Resources", D(("XObject", D(("Im0", image))))),
            ("Contents", contents),
            .. extraPageEntries,
        ]));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>Opens the PDF written by <see cref="ImagePdfBytes"/>.</summary>
    public static PdfDocument ImagePdf(Func<PdfWriter, PdfIndirectReference> writeImage, string content = "q 100 0 0 100 0 0 cm /Im0 Do Q") =>
        PdfDocument.Open(ImagePdfBytes(writeImage, content));

    /// <summary>A one-page PDF with a single image XObject built from <paramref name="entries"/> and <paramref name="data"/>.</summary>
    public static PdfDocument ImagePdf(IEnumerable<(string Key, PdfObject Value)> entries, byte[] data) =>
        ImagePdf(writer => writer.WriteObject(new PdfStream(D([.. entries]), data)));

    public static PdfImageXObject SingleImage(PdfDocument document) => Assert.Single(document.Pages[0].GetImageXObjects());

    public static RasterImage Extract(IEnumerable<(string Key, PdfObject Value)> entries, byte[] data, ImageDecodeLimits? limits = null) =>
        SingleImage(ImagePdf(entries, data)).ToRasterImage(limits);

    /// <summary>A deterministic pattern touching many byte values; Mono1 gets a checkerboard.</summary>
    public static RasterImage Pattern(int width, int height, PixelFormat format, double dpiX = 72, double dpiY = 72)
    {
        var image = new RasterImage(width, height, format, dpiX, dpiY);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var color = new RgbaColor(
                    (byte)((x * 37) + (y * 11)),
                    (byte)((x * 5) ^ (y * 29)),
                    (byte)((x + y) * 13),
                    (byte)(255 - ((x * 7) + (y * 3))));
                RgbaColor checker = ((x / 3) + (y / 2)) % 2 == 0 ? RgbaColor.White : RgbaColor.Black;
                image.SetPixel(x, y, format == PixelFormat.Mono1 ? checker : color);
            }
        }

        return image;
    }

    /// <summary>Asserts identical size, format and every pixel.</summary>
    public static void AssertPixelsEqual(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height, expected.Format), (actual.Width, actual.Height, actual.Format));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                if (expected.GetPixel(x, y) != actual.GetPixel(x, y))
                {
                    Assert.Fail($"Pixel ({x},{y}): expected {expected.GetPixel(x, y)}, got {actual.GetPixel(x, y)}");
                }
            }
        }
    }

    public static void AssertColorNear(RgbaColor expected, RgbaColor actual, int tolerance)
    {
        bool near = Math.Abs(expected.R - actual.R) <= tolerance
            && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance
            && Math.Abs(expected.A - actual.A) <= tolerance;
        Assert.True(near, $"Expected {expected} ± {tolerance}, got {actual}");
    }

    public static CodecRegistry Registry() => new CodecRegistry().RegisterDefaultImageCodecs().RegisterPdfCodec();

    public static byte[] Encode(IFormatCodec codec, Document document, EncodeOptions? options = null)
    {
        using var output = new MemoryStream();
        codec.Encode(document, output, options);
        return output.ToArray();
    }

    /// <remarks>
    /// The input stream is deliberately left open (a <see cref="MemoryStream"/> holds no unmanaged resources): lazily
    /// decoded documents such as TIFF read a seekable input in place until the document is disposed.
    /// </remarks>
    public static Document Decode(IFormatCodec codec, byte[] data, DecodeOptions? options = null) =>
        codec.Decode(new MemoryStream(data, writable: false), options);

    public static byte[] Convert(CodecRegistry registry, byte[] input, DocumentFormat target, EncodeOptions? options = null)
    {
        using var source = new MemoryStream(input, writable: false);
        using var output = new MemoryStream();
        registry.Convert(source, output, target, encodeOptions: options);
        return output.ToArray();
    }

    /// <summary>A valid 0-page PDF.</summary>
    public static byte[] EmptyPdf()
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference pages = writer.WriteObject(D(("Type", N("Pages")), ("Kids", A()), ("Count", I(0))));
        writer.Finish(writer.WriteObject(D(("Type", N("Catalog")), ("Pages", pages))));
        return output.ToArray();
    }

    /// <summary>A 3-page mixed-format (Rgb24, Gray8, Mono1) fixture array.</summary>
    public static RasterImage[] ThreePages() =>
    [
        Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
        Pattern(12, 40, PixelFormat.Gray8, 200, 100),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
    ];

    /// <summary>A deterministic random-noise Rgb24 image.</summary>
    public static RasterImage Noise(int width, int height, int seed, double dpiX = 150, double dpiY = 150)
    {
        var image = new RasterImage(width, height, PixelFormat.Rgb24, dpiX, dpiY);
        new Random(seed).NextBytes(image.Data);
        return image;
    }

    /// <summary>
    /// Builds <paramref name="pageCount"/> vector pages where each page checks, while it is being rendered, that the
    /// previous page's raster has already become unreachable.
    /// </summary>
    public static (List<DocumentPage> Pages, List<int> StillAlive) CreateReachabilityTrackingPages(int pageCount = 3)
    {
        var previous = new WeakReference?[pageCount];
        var stillAlive = new List<int>();
        var pages = new List<DocumentPage>();
        for (int i = 0; i < pageCount; i++)
        {
            int index = i;
            pages.Add(DocumentPage.FromVector(72, 72, _ =>
            {
                if (index > 0)
                {
#pragma warning disable S1215 // the test is about reachability: it must force a collection
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
#pragma warning restore S1215
                    if (previous[index - 1]!.IsAlive)
                    {
                        stillAlive.Add(index - 1);
                    }
                }

                RasterImage image = Pattern(64, 64, PixelFormat.Rgb24);
                previous[index] = new WeakReference(image);
                return image;
            }));
        }

        return (pages, stillAlive);
    }
}

/// <summary>A non-seekable, single-direction stream wrapper (read-only or write-only).</summary>
internal sealed class ForwardOnlyStream(Stream inner, bool readable) : Stream
{
    public override bool CanRead => readable;

    public override bool CanSeek => false;

    public override bool CanWrite => !readable;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) =>
        readable ? inner.Read(buffer, offset, count) : throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (readable)
        {
            throw new NotSupportedException();
        }

        inner.Write(buffer, offset, count);
    }
}
