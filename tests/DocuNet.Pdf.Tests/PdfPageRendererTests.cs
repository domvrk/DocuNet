using System.Text;
using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Pdf.Filters;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary>Graphics-state, clipping, stencil, rotation and work-limit tests for the page renderer.</summary>
public sealed class PdfPageRendererTests
{
    private static readonly RgbaColor Green = new(0, 255, 0);
    private static readonly RgbaColor Blue = new(0, 0, 255);

    private readonly PdfCodec _codec = new();

    [Fact]
    public void Clipped_Image_Is_Painted_Only_Inside_The_Clip_Rectangle()
    {
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new byte[] { 0 })),
            content: "q 0 0 50 100 re W n 100 0 0 100 0 0 cm /Im0 Do Q");

        RasterImage raster = Render(pdf);

        // A clip disables the lossless full-page fast path: the page is composited at the requested DPI.
        Assert.Equal((100, 100, PixelFormat.Rgb24), (raster.Width, raster.Height, raster.Format));
        Assert.Equal(RgbaColor.Black, raster.GetPixel(10, 50));
        Assert.Equal(RgbaColor.Black, raster.GetPixel(49, 99));
        Assert.Equal(RgbaColor.White, raster.GetPixel(50, 50));
        Assert.Equal(RgbaColor.White, raster.GetPixel(99, 0));
    }

    [Fact]
    public void Clip_Is_Restored_By_Q_And_Nested_Clips_Intersect()
    {
        // Image 1 is clipped to the intersection of two rectangles (x 25..50, y 0..100); after Q the second draw is unclipped.
        byte[] pdf = PagePdfBytes(
            writer => [("Im0", GrayImage(writer, 0)), ("Im1", RgbImage(writer, Green))],
            "q 0 0 50 100 re W n 25 0 75 100 re W* n q 100 0 0 100 0 0 cm /Im0 Do Q Q q 100 0 0 20 0 0 cm /Im1 Do Q");

        RasterImage raster = Render(pdf);
        Assert.Equal(RgbaColor.White, raster.GetPixel(10, 10));
        Assert.Equal(RgbaColor.Black, raster.GetPixel(30, 10));
        Assert.Equal(RgbaColor.White, raster.GetPixel(60, 10));
        Assert.Equal(Green, raster.GetPixel(90, 95)); // the bottom strip was drawn after Q, without the clip
    }

    [Fact]
    public void Stencil_Mask_Paints_Only_Marked_Samples_In_The_Fill_Color()
    {
        // Green page background, then a 2x1 stencil: sample 0 is painted (blue), sample 1 leaves the green alone.
        byte[] pdf = PagePdfBytes(
            writer => [("Bg", RgbImage(writer, Green)), ("Mask", StencilImage(writer, 0b0100_0000))],
            "q 100 0 0 100 0 0 cm /Bg Do Q q 0 0 1 rg 100 0 0 100 0 0 cm /Mask Do Q");

        RasterImage raster = Render(pdf);
        Assert.Equal(Blue, raster.GetPixel(25, 50));
        Assert.Equal(Green, raster.GetPixel(75, 50));
    }

    [Fact]
    public void Full_Page_Stencil_Is_Composited_With_The_Fill_Color_Not_Returned_As_Mono()
    {
        byte[] pdf = PagePdfBytes(
            writer => [("Mask", StencilImage(writer, 0b0100_0000))],
            "0.5 g q 100 0 0 100 0 0 cm /Mask Do Q");

        RasterImage raster = Render(pdf);
        Assert.Equal(PixelFormat.Rgb24, raster.Format);
        Assert.Equal(new RgbaColor(128, 128, 128), raster.GetPixel(25, 50));
        Assert.Equal(RgbaColor.White, raster.GetPixel(75, 50));
    }

    [Fact]
    public void Clipped_Stencil_Respects_Both_Mask_And_Clip()
    {
        byte[] pdf = PagePdfBytes(
            writer => [("Mask", StencilImage(writer, 0b0000_0000))], // both samples painted
            "q 0 0 25 100 re W n 1 0 0 rg 100 0 0 100 0 0 cm /Mask Do Q");

        RasterImage raster = Render(pdf);
        Assert.Equal(new RgbaColor(255, 0, 0), raster.GetPixel(10, 50));
        Assert.Equal(RgbaColor.White, raster.GetPixel(30, 50));
        Assert.Equal(RgbaColor.White, raster.GetPixel(75, 50));
    }

    [Fact]
    public void Deep_Q_Nesting_Throws_Instead_Of_Corrupting_The_Graphics_State()
    {
        string content = string.Concat(Enumerable.Repeat("q ", 300)) + "100 0 0 100 0 0 cm /Im0 Do";
        byte[] pdf = ImagePdfBytes(writer => GrayImage(writer, 0), content);
        Assert.Throws<ImageCodecException>(() => Render(pdf));

        // Unbalanced Q (more Q than q) is harmless and leaves the CTM untouched.
        byte[] unbalanced = ImagePdfBytes(writer => GrayImage(writer, 0), "Q Q q 100 0 0 100 0 0 cm Q Q 100 0 0 100 0 0 cm /Im0 Do");
        Assert.Equal(PixelFormat.Gray8, Render(unbalanced).Format); // the full-page fast path still applies
    }

    [Fact]
    public void ID_Only_Skips_Inline_Image_Data_After_BI()
    {
        // A stray ID (no BI) must not swallow the rest of the content.
        byte[] stray = ImagePdfBytes(writer => GrayImage(writer, 7), "ID q 100 0 0 100 0 0 cm /Im0 Do Q");
        RasterImage raster = Render(stray);
        Assert.Equal((1, 1, PixelFormat.Gray8), (raster.Width, raster.Height, raster.Format));

        // Real inline image data containing "/Im0 Do" is skipped; only the outer draw counts (so it is the native fast path).
        byte[] inline = ImagePdfBytes(
            writer => GrayImage(writer, 7),
            "BI /W 8 /H 1 /CS /G /BPC 8 ID /Im0 Do EI q 100 0 0 100 0 0 cm /Im0 Do Q");
        Assert.Equal(PixelFormat.Gray8, Render(inline).Format);

        // "EI" inside a longer token (EIx) does not end the data.
        byte[] boundary = ImagePdfBytes(
            writer => GrayImage(writer, 7),
            "BI /W 8 /H 1 /CS /G /BPC 8 ID EIx /Im0 Do EI q 100 0 0 100 0 0 cm /Im0 Do Q");
        Assert.Equal(PixelFormat.Gray8, Render(boundary).Format);
    }

    [Fact]
    public void Too_Many_Image_Draws_Throw_Instead_Of_Returning_A_Partial_Page()
    {
        string content = "q 1 0 0 1 0 0 cm " + string.Concat(Enumerable.Repeat("/Im0 Do ", 4097)) + "Q";
        byte[] pdf = ImagePdfBytes(writer => GrayImage(writer, 0), content);
        Assert.Throws<ImageCodecException>(() => Render(pdf));

        // 4096 draws of the same image are fine: it is decoded once and reused.
        string allowed = "q 1 0 0 1 0 0 cm " + string.Concat(Enumerable.Repeat("/Im0 Do ", 4096)) + "Q";
        Assert.Equal(PixelFormat.Rgb24, Render(ImagePdfBytes(writer => GrayImage(writer, 0), allowed)).Format);
    }

    [Fact]
    public void Long_Runs_Of_Numbers_Only_Keep_The_Current_Operands()
    {
        // 100,000 numbers before cm: only the last six are its operands.
        string content = string.Concat(Enumerable.Repeat("9 ", 100_000)) + "100 0 0 100 0 0 cm /Im0 Do";
        RasterImage raster = Render(ImagePdfBytes(writer => GrayImage(writer, 5), content));
        Assert.Equal((1, 1, PixelFormat.Gray8), (raster.Width, raster.Height, raster.Format));
    }

    [Fact]
    public void Repeated_Contents_References_Are_Bounded_In_Total()
    {
        // One 1 MiB content stream (compressing to a few KiB) referenced 100 times would expand to 100 MiB.
        byte[] oneMiB = new byte[1 << 20];
        Array.Fill(oneMiB, (byte)' ');
        byte[] pdf = PagePdfBytes(
            writer => [("Im0", GrayImage(writer, 0))],
            contents: writer =>
            {
                PdfIndirectReference stream = writer.WriteObject(new PdfStream(D(("Filter", N("FlateDecode"))), TestHelpers.ZlibCompress(oneMiB)));
                return new PdfArray(Enumerable.Repeat<PdfObject>(stream, 100));
            });

        PdfPage page = PdfDocument.Open(pdf).Pages[0];
        Assert.Throws<PdfFilterException>(() => page.GetDecodedContentBytes());
        Assert.Throws<ImageCodecException>(() => Render(pdf));

        // A handful of references stays within the budget and is joined with newlines.
        byte[] few = PagePdfBytes(
            writer => [("Im0", GrayImage(writer, 0))],
            contents: writer =>
            {
                PdfIndirectReference stream = writer.WriteObject(new PdfStream(PdfDictionary.Empty, "q Q"u8.ToArray()));
                return A(stream, stream, stream);
            });
        Assert.Equal("q Q\nq Q\nq Q", Encoding.Latin1.GetString(PdfDocument.Open(few).Pages[0].GetDecodedContentBytes()));
    }

    [Fact]
    public void Composite_Checks_The_Rgba_Buffer_Before_Converting()
    {
        // A 300x300 gray image decodes to 90,000 bytes (within the limit) but would need 360,000 bytes as RGBA.
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(300, 300, N("DeviceGray"), 8)]), new byte[300 * 300])),
            content: "q 50 0 0 50 0 0 cm /Im0 Do Q");
        var codec = new PdfCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 200_000 });
        Assert.Throws<ImageCodecException>(() => Decode(codec, pdf).Pages[0].RenderToRaster(72));
    }

    [Fact]
    public void Rotation_Checks_The_Rotated_Buffer_Before_Allocating()
    {
        // An 8x1 Mono1 image is 1 byte; rotated 90° it is 1x8 = 8 bytes (one padded byte per row).
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(8, 1, N("DeviceGray"), 1)]), new byte[] { 0b1010_1010 })),
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            ("Rotate", I(90)));

        var tight = new PdfCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 4 });
        Assert.Throws<ImageCodecException>(() => Decode(tight, pdf).Pages[0].RenderToRaster());

        RasterImage rotated = Decode(new PdfCodec(new ImageDecodeLimits { MaxPixelBufferBytes = 8 }), pdf).Pages[0].RenderToRaster();
        Assert.Equal((1, 8, PixelFormat.Mono1), (rotated.Width, rotated.Height, rotated.Format));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb24, 90)]
    [InlineData(PixelFormat.Rgb24, 180)]
    [InlineData(PixelFormat.Rgb24, 270)]
    [InlineData(PixelFormat.Mono1, 90)]
    [InlineData(PixelFormat.Mono1, 180)]
    [InlineData(PixelFormat.Mono1, 270)]
    public void Rotation_Places_Every_Pixel_Of_An_Asymmetric_Image(PixelFormat format, int rotation)
    {
        const int width = 11;
        const int height = 3;
        RasterImage source = Pattern(width, height, format);
        (PdfObject colorSpace, int bpc) = format == PixelFormat.Mono1 ? ((PdfObject)N("DeviceGray"), 1) : (N("DeviceRGB"), 8);
        byte[] pdf = ImagePdfBytes(
            writer => writer.WriteObject(new PdfStream(D([.. ImageHeader(width, height, colorSpace, bpc)]), source.Data.ToArray())),
            "q 100 0 0 100 0 0 cm /Im0 Do Q",
            ("Rotate", I(rotation)));

        RasterImage raster = Render(pdf);
        bool swap = rotation != 180;
        Assert.Equal((swap ? height : width, swap ? width : height, format), (raster.Width, raster.Height, raster.Format));

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                // Clockwise rotation (§7.7.3.3 /Rotate).
                (int tx, int ty) = rotation switch
                {
                    90 => (height - 1 - y, x),
                    180 => (width - 1 - x, height - 1 - y),
                    _ => (y, width - 1 - x),
                };
                Assert.True(
                    source.GetPixel(x, y) == raster.GetPixel(tx, ty),
                    $"{format} {rotation}°: source ({x},{y}) {source.GetPixel(x, y)} should be at ({tx},{ty}), found {raster.GetPixel(tx, ty)}");
            }
        }
    }

    [Fact]
    public void MaxPages_Is_Enforced_On_The_Whole_Page_Tree_Whatever_The_Range()
    {
        byte[] pdf = new PdfDocumentBuilder()
            .AddImagePage(new RasterImage(2, 2, PixelFormat.Gray8))
            .AddImagePage(new RasterImage(3, 3, PixelFormat.Gray8))
            .ToArray();

        var onePage = new PdfCodec(new ImageDecodeLimits { MaxPages = 1 });
        Assert.Throws<ImageCodecException>(() => Decode(onePage, pdf));
        Assert.Throws<ImageCodecException>(() => Decode(onePage, pdf, new DecodeOptions { PageCount = 1 }));

        Assert.Equal(2, Decode(new PdfCodec(new ImageDecodeLimits { MaxPages = 2 }), pdf).PageCount);

        PdfDocument document = PdfDocument.Open(pdf);
        Assert.False(document.TryGetPages(1, out _));
        Assert.True(document.TryGetPages(2, out IReadOnlyList<PdfPage> pages));
        Assert.Equal(2, pages.Count);
    }

    [Fact]
    public void Non_Seekable_Input_Is_Read_At_Most_One_Byte_Past_The_Limit()
    {
        byte[] data = new byte[300_000];
        "%PDF-1.4\n"u8.CopyTo(data);
        const int limit = 1000;
        using var backing = new MemoryStream(data);
        var counting = new CountingReadStream(backing);

        Assert.Throws<ImageCodecException>(() => new PdfCodec(new ImageDecodeLimits { MaxInputBytes = limit }).Decode(counting));
        Assert.True(counting.BytesRead <= limit + 1, $"read {counting.BytesRead} bytes for a {limit} byte limit");
    }

    private RasterImage Render(byte[] pdf) => Decode(_codec, pdf).Pages[0].RenderToRaster(72);

    private static PdfIndirectReference GrayImage(PdfWriter writer, byte value) =>
        writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceGray"), 8)]), new[] { value }));

    private static PdfIndirectReference RgbImage(PdfWriter writer, RgbaColor color) =>
        writer.WriteObject(new PdfStream(D([.. ImageHeader(1, 1, N("DeviceRGB"), 8)]), new[] { color.R, color.G, color.B }));

    /// <summary>A 2x1 stencil mask whose two samples are the top bits of <paramref name="bits"/> (0 = painted).</summary>
    private static PdfIndirectReference StencilImage(PdfWriter writer, byte bits) =>
        writer.WriteObject(new PdfStream(
            D(("Type", N("XObject")), ("Subtype", N("Image")), ("Width", I(2)), ("Height", I(1)), ("ImageMask", PdfBoolean.True)),
            new[] { bits }));

    /// <summary>A one-page 100 × 100 pt PDF with several named image XObjects and the given content.</summary>
    private static byte[] PagePdfBytes(
        Func<PdfWriter, (string Name, PdfIndirectReference Image)[]> images,
        string content = "",
        Func<PdfWriter, PdfObject>? contents = null)
    {
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference catalog = writer.Allocate();
        PdfIndirectReference pages = writer.Allocate();
        (string Name, PdfIndirectReference Image)[] xobjects = images(writer);
        PdfObject contentsValue = contents?.Invoke(writer)
            ?? writer.WriteObject(new PdfStream(PdfDictionary.Empty, TestHelpers.Latin1(content)));
        PdfIndirectReference page = writer.WriteObject(D(
            ("Type", N("Page")),
            ("Parent", pages),
            ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Resources", D(("XObject", D([.. xobjects.Select(x => (x.Name, (PdfObject)x.Image))])))),
            ("Contents", contentsValue)));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.WriteObject(catalog, D(("Type", N("Catalog")), ("Pages", pages)));
        writer.Finish(catalog);
        return output.ToArray();
    }

    /// <summary>A non-seekable read stream that counts the bytes handed out.</summary>
    private sealed class CountingReadStream(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
