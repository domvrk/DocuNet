using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Png;
using DocuNet.Imaging.Tiff;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

#pragma warning disable S6966 // the synchronous API produces the reference bytes on purpose

/// <summary>
/// Page-by-page conversion (<see cref="CodecRegistry.ConvertPagesAsync"/>) of multi-page TIFFs and PDFs into PNGs, and
/// format-preserving rotation (<see cref="CodecRegistry.RotateAsync"/>) of TIFFs and PNGs, over streams that refuse
/// every synchronous operation: the results match the synchronous API byte for byte.
/// </summary>
public sealed class AsyncPagesAndRotationTests
{
    /// <summary>One fax compression stands for all: CodecRegistryPagesAndRotationTests covers each of them, sync and async.</summary>
    public static TheoryData<TiffCompression> Compressions => [TiffCompression.Deflate, TiffCompression.CcittGroup4];

    [Theory]
    [MemberData(nameof(Compressions))]
    public async Task Multi_Page_Tiff_To_Png_Pages_With_Async_Only_Streams(TiffCompression compression)
    {
        RasterImage[] pages = compression == TiffCompression.Deflate ? MixedPages() : [.. MixedPages().Select(p => p.ConvertTo(PixelFormat.Mono1))];
        byte[] tiff = Encode(new TiffCodec(compression: compression), new Document(pages.Select(DocumentPage.FromRaster)));

        var expected = new List<MemoryStream>();
        Assert.Equal(pages.Length, Registry().ConvertPages(new MemoryStream(tiff, writable: false), DocumentFormat.Png, i => Add(expected, new MemoryStream(), i)));

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(tiff);
        var outputs = new List<AsyncOnlyStream>();
        int count = await Registry().ConvertPagesAsync(input, DocumentFormat.Png, i => Add(outputs, AsyncOnlyStream.ForWriting(), i));

        Assert.Equal(pages.Length, count);
        Assert.Equal(tiff.Length, input.Transferred);
        for (int i = 0; i < pages.Length; i++)
        {
            byte[] png = outputs[i].ToArray();
            Assert.Equal(expected[i].ToArray(), png);
            AssertPixelsEqual(pages[i], Assert.Single(Decode(new PngCodec(), png).Pages).RenderToRaster());
        }
    }

    [Fact]
    public async Task Multi_Page_Pdf_To_Png_Pages_With_Async_Only_Streams()
    {
        // Image-only pages render losslessly at their native resolution.
        RasterImage[] pages = MixedPages();
        byte[] tiff = Encode(new TiffCodec(), new Document(pages.Select(DocumentPage.FromRaster)));
        byte[] pdf = Convert(Registry(), tiff, DocumentFormat.Pdf);

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(pdf);
        var outputs = new List<AsyncOnlyStream>();
        Assert.Equal(pages.Length, await Registry().ConvertPagesAsync(input, DocumentFormat.Png, i => Add(outputs, AsyncOnlyStream.ForWriting(), i)));
        for (int i = 0; i < pages.Length; i++)
        {
            RasterImage page = Assert.Single(Decode(new PngCodec(), outputs[i].ToArray()).Pages).RenderToRaster();
            AssertPixelsEqual(pages[i], page.Format == pages[i].Format ? page : page.ConvertTo(pages[i].Format));
        }

        // Text pages render at the requested DPI, one PNG each.
        byte[] text = new PdfDocumentBuilder().AddTextPage("First page").AddTextPage("Second page").AddTextPage("Third page").ToArray();
        await using AsyncOnlyStream textInput = AsyncOnlyStream.ForReading(text);
        var textOutputs = new List<AsyncOnlyStream>();
        int count = await Registry().ConvertPagesAsync(
            textInput,
            DocumentFormat.Png,
            i => Add(textOutputs, AsyncOnlyStream.ForWriting(), i),
            new DecodeOptions { StartPage = 1 },
            new EncodeOptions { RenderDpi = 36 });
        Assert.Equal(2, count);
        using Document source = Decode(new PdfCodec(), text);
        for (int i = 0; i < 2; i++)
        {
            RasterImage page = Assert.Single(Decode(new PngCodec(), textOutputs[i].ToArray()).Pages).RenderToRaster();
            Assert.Equal((int)Math.Round(source.Pages[i + 1].WidthPoints / 2), page.Width, 1.0);
            Assert.Equal((int)Math.Round(source.Pages[i + 1].HeightPoints / 2), page.Height, 1.0);
        }
    }

    [Theory]
    [MemberData(nameof(Compressions))]
    public async Task Tiff_Rotates_In_Place_Format_With_Async_Only_Streams(TiffCompression compression)
    {
        RasterImage[] pages = compression == TiffCompression.Deflate ? MixedPages() : [.. MixedPages().Select(p => p.ConvertTo(PixelFormat.Mono1))];
        byte[] tiff = Encode(new TiffCodec(compression: compression), new Document(pages.Select(DocumentPage.FromRaster)));
        CodecRegistry registry = Registry().Register(new TiffCodec(compression: compression));

        using var expected = new MemoryStream();
        registry.Rotate(new MemoryStream(tiff, writable: false), expected, RotationAngle.Clockwise90);

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(tiff);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await registry.RotateAsync(input, output, RotationAngle.Clockwise90);

        byte[] rotated = output.ToArray();
        Assert.Equal(expected.ToArray(), rotated);
        Assert.Equal(DocumentFormat.Tiff, registry.DetectFormat(rotated));
        using Document decoded = Decode(new TiffCodec(), rotated);
        Assert.Equal(pages.Length, decoded.PageCount);
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(pages[i].Rotate(RotationAngle.Clockwise90), decoded.Pages[i].RenderToRaster());
        }

        // Only the last page, from a seekable async-only input.
        await using AsyncOnlyStream seekable = AsyncOnlyStream.ForSeekableReading(tiff);
        await using AsyncOnlyStream pageOutput = AsyncOnlyStream.ForWriting();
        await registry.RotatePageAsync(seekable, pageOutput, pages.Length - 1, RotationAngle.Clockwise180);
        Assert.Equal(0, seekable.SyncReadAttempts);
        using Document onePage = Decode(new TiffCodec(), pageOutput.ToArray());
        for (int i = 0; i < pages.Length; i++)
        {
            AssertPixelsEqual(i == pages.Length - 1 ? pages[i].Rotate(RotationAngle.Clockwise180) : pages[i], onePage.Pages[i].RenderToRaster());
        }
    }

    [Theory]
    [InlineData(PixelFormat.Mono1)]
    [InlineData(PixelFormat.Gray8)]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Rgba32)]
    public async Task Png_Rotates_And_Stays_Png_With_Async_Only_Streams(PixelFormat format)
    {
        RasterImage source = Pattern(29, 11, format, 300, 120);
        byte[] png = Encode(new PngCodec(), Document.FromRaster(source));

        using var expected = new MemoryStream();
        Registry().Rotate(new MemoryStream(png, writable: false), expected, RotationAngle.Clockwise270);

        await using AsyncOnlyStream input = AsyncOnlyStream.ForReading(png);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().RotateAsync(input, output, RotationAngle.Clockwise270);

        byte[] rotated = output.ToArray();
        Assert.Equal(expected.ToArray(), rotated);
        Assert.Equal(DocumentFormat.Png, Registry().DetectFormat(rotated));
        RasterImage decoded = Assert.Single(Decode(new PngCodec(), rotated).Pages).RenderToRaster();
        AssertPixelsEqual(source.Rotate(RotationAngle.Clockwise270), decoded);
        Assert.Equal((11, 29), (decoded.Width, decoded.Height));
        Assert.Equal(120, decoded.DpiX, 0.05);
        Assert.Equal(300, decoded.DpiY, 0.05);
    }

    public static TheoryData<string, FlipMode> FlipCases => new()
    {
        { "png", FlipMode.Horizontal },
        { "tiff", FlipMode.Vertical },
        { "jpeg", FlipMode.Horizontal },
    };

    [Theory]
    [MemberData(nameof(FlipCases))]
    public async Task Flip_Keeps_The_Format_With_Async_Only_Streams(string name, FlipMode mode)
    {
        RasterImage source = Pattern(29, 11, PixelFormat.Rgb24, 300, 120).WithOrientation(ExifOrientation.RightTop);
        byte[] input = Encode(ImageCodec(name), Document.FromRaster(source));

        using var expected = new MemoryStream();
        Registry().Flip(new MemoryStream(input, writable: false), expected, mode);

        await using AsyncOnlyStream asyncInput = AsyncOnlyStream.ForReading(input);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().FlipAsync(asyncInput, output, mode);

        byte[] flipped = output.ToArray();
        Assert.Equal(expected.ToArray(), flipped);
        RasterImage decoded = Assert.Single(Decode(ImageCodec(name), flipped).Pages).RenderToRaster();
        Assert.Equal((29, 11), (decoded.Width, decoded.Height));
        Assert.Equal(ExifOrientation.TopLeft, decoded.Orientation);
        if (name != "jpeg")
        {
            AssertPixelsEqual(source.Flip(mode), decoded);
        }
    }

    [Theory]
    [InlineData("png", false)]
    [InlineData("tiff", true)]
    [InlineData("jpeg", false)]
    public async Task AutoOrient_Keeps_The_Format_With_Async_Only_Streams(string name, bool seekable)
    {
        RasterImage source = Pattern(29, 11, PixelFormat.Rgb24, 300, 120).WithOrientation(ExifOrientation.RightTop);
        byte[] input = Encode(ImageCodec(name), Document.FromRaster(source));

        using var expected = new MemoryStream();
        Registry().AutoOrient(new MemoryStream(input, writable: false), expected);

        await using AsyncOnlyStream asyncInput = seekable ? AsyncOnlyStream.ForSeekableReading(input) : AsyncOnlyStream.ForReading(input);
        await using AsyncOnlyStream output = AsyncOnlyStream.ForWriting();
        await Registry().AutoOrientAsync(asyncInput, output);

        byte[] upright = output.ToArray();
        Assert.Equal(expected.ToArray(), upright);
        Assert.Equal(0, asyncInput.SyncReadAttempts);
        RasterImage decoded = Assert.Single(Decode(ImageCodec(name), upright).Pages).RenderToRaster();
        Assert.Equal((11, 29), (decoded.Width, decoded.Height));
        Assert.Equal(ExifOrientation.TopLeft, decoded.Orientation);
        Assert.Equal(120, decoded.DpiX, 0.05);
        Assert.Equal(300, decoded.DpiY, 0.05);
        if (name != "jpeg")
        {
            AssertPixelsEqual(source.AutoOrient(), decoded);
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    private static IFormatCodec ImageCodec(string name) => name switch
    {
        "png" => new PngCodec(),
        "jpeg" => new JpegCodec(),
        _ => new TiffCodec(),
    };

    private static RasterImage[] MixedPages() =>
    [
        Pattern(31, 17, PixelFormat.Rgb24, 300, 300),
        Pattern(12, 40, PixelFormat.Gray8, 200, 100),
        Pattern(45, 9, PixelFormat.Mono1, 72, 72),
    ];

    private static T Add<T>(List<T> outputs, T stream, int index)
        where T : Stream
    {
        Assert.Equal(outputs.Count, index);
        outputs.Add(stream);
        return stream;
    }
}
