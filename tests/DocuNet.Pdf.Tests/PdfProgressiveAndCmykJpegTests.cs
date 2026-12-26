using DocuNet.Core.Codecs;
using DocuNet.Core.Documents;
using DocuNet.Core.Imaging;
using DocuNet.Imaging;
using DocuNet.Imaging.Jpeg;
using DocuNet.Imaging.Tests;
using DocuNet.Pdf.Objects;
using DocuNet.Pdf.Parsing;
using DocuNet.Pdf.Writing;
using Xunit;
using static DocuNet.Pdf.Tests.PdfImageTestHelpers;

namespace DocuNet.Pdf.Tests;

/// <summary><c>/DCTDecode</c> images that are progressive or have four components (CMYK/YCCK), read and embedded.</summary>
public sealed class PdfProgressiveAndCmykJpegTests
{
    private static readonly PdfArray InvertedDecode = A(I(1), I(0), I(1), I(0), I(1), I(0), I(1), I(0));

    [Theory]
    [InlineData(PixelFormat.Rgb24)]
    [InlineData(PixelFormat.Gray8)]
    public void Progressive_Images_Are_Extracted_And_Embedded_Verbatim(PixelFormat format)
    {
        byte[] jpeg = Encode(
            new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }),
            Document.FromRaster(Pattern(40, 30, format)));
        RasterImage expected = DecodeJpeg(jpeg);

        AssertPixelsEqual(expected, Extract(JpegEntries(40, 30, format == PixelFormat.Gray8 ? "DeviceGray" : "DeviceRGB"), jpeg));

        PdfImageXObject embedded = SingleImage(PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray()));
        Assert.Equal(jpeg, embedded.RawData.ToArray());
        AssertPixelsEqual(expected, embedded.ToRasterImage());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 2)]
    public void An_Adobe_Cmyk_Image_With_An_Inverting_Decode_Array_Matches_The_Standalone_File(bool progressive, byte transform)
    {
        byte[] jpeg = JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(33, 21), progressive, extraSegments: JpegTestWriter.Adobe(transform));

        AssertPixelsEqual(DecodeJpeg(jpeg), Extract([.. JpegEntries(33, 21, "DeviceCMYK"), ("Decode", InvertedDecode)], jpeg));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_A_Decode_Array_The_Stored_Samples_Are_The_Inks(bool progressive)
    {
        // The same samples as a raw DeviceCMYK image: the Adobe marker does not invert anything in a PDF.
        RasterImage[] planes = JpegTestWriter.SmoothPlanes(33, 21);
        RasterImage extracted = Extract(
            JpegEntries(33, 21, "DeviceCMYK"), JpegTestWriter.Merge(planes, progressive, extraSegments: JpegTestWriter.Adobe(0)));
        RasterImage raw = Extract(ImageHeader(33, 21, N("DeviceCMYK"), 8), Interleave(planes));

        AssertPixelsNear(raw, extracted);
    }

    [Fact]
    public void Color_Transform_Selects_Ycck_Only_Without_An_Adobe_Marker()
    {
        RasterImage[] planes = JpegTestWriter.SmoothPlanes(33, 21);
        byte[] plain = JpegTestWriter.Merge(planes, progressive: false);
        byte[] adobeCmyk = JpegTestWriter.Merge(planes, progressive: false, extraSegments: JpegTestWriter.Adobe(0));
        byte[] adobeYcck = JpegTestWriter.Merge(planes, progressive: false, extraSegments: JpegTestWriter.Adobe(2));
        (string, PdfObject) hint = ("DecodeParms", D(("ColorTransform", I(1))));
        RasterImage cmyk = Extract(JpegEntries(33, 21, "DeviceCMYK"), adobeCmyk);
        RasterImage ycck = Extract(JpegEntries(33, 21, "DeviceCMYK"), adobeYcck);
        Assert.False(cmyk.ReadOnlyData.SequenceEqual(ycck.ReadOnlyData));

        AssertPixelsEqual(cmyk, Extract(JpegEntries(33, 21, "DeviceCMYK"), plain)); // four components default to no transform
        AssertPixelsEqual(ycck, Extract([.. JpegEntries(33, 21, "DeviceCMYK"), hint], plain));
        AssertPixelsEqual(cmyk, Extract([.. JpegEntries(33, 21, "DeviceCMYK"), hint], adobeCmyk)); // the marker wins
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    public void AddJpegPage_Embeds_Cmyk_Files_Verbatim(bool progressive, int? transform)
    {
        byte[] jpeg = JpegTestWriter.Merge(
            JpegTestWriter.SmoothPlanes(33, 21), progressive, extraSegments: transform is { } t ? JpegTestWriter.Adobe((byte)t) : null);

        PdfImageXObject image = SingleImage(PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray()));

        Assert.Equal("DeviceCMYK", Assert.IsType<PdfName>(image.ColorSpace).Value);
        Assert.Equal(transform is not null, image.Stream.Dictionary.ContainsKey("Decode"));
        Assert.Equal(jpeg, image.RawData.ToArray());
        AssertPixelsEqual(DecodeJpeg(jpeg), image.ToRasterImage());
    }

    [Theory]
    [InlineData(true, 0, null)]
    [InlineData(true, 2, null)]
    [InlineData(false, 2, null)]
    [InlineData(true, 2, 0)] // the last marker wins
    public void AddJpegPage_Honors_An_Adobe_Marker_Between_Scans(bool progressive, byte transform, int? headerTransform)
    {
        byte[] jpeg = JpegTestWriter.Merge(
            JpegTestWriter.SmoothPlanes(33, 21), progressive, extraSegments: headerTransform is { } h ? JpegTestWriter.Adobe((byte)h) : null);
        int firstScanEnd = JpegTestWriter.Segments(jpeg).First(s => s.Marker == 0xDA).End;
        jpeg = [.. jpeg[..firstScanEnd], .. JpegTestWriter.Adobe(transform), .. jpeg[firstScanEnd..]];
        RasterImage expected = DecodeJpeg(jpeg);

        byte[] pdf = new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray();

        Assert.Equal(transform, JpegHeaderInfo.Read(jpeg).AdobeTransform);
        PdfImageXObject image = SingleImage(PdfDocument.Open(pdf));
        Assert.True(image.Stream.Dictionary.ContainsKey("Decode"));
        Assert.Equal(jpeg, image.RawData.ToArray());
        AssertPixelsEqual(expected, image.ToRasterImage());
        AssertPixelsEqual(expected, Decode(new PdfCodec(), pdf).Pages[0].RenderToRaster());
    }

    [Theory]
    [InlineData("DeviceRGB", 28_672)] // all 3 x 8192 coefficient bytes next to the first 4096 byte plane
    [InlineData("DeviceCMYK", 36_864)] // all 4 x 8192 coefficient bytes next to the first plane
    public void Extraction_Limits_The_Peak_Memory_Of_A_Progressive_Image(string colorSpace, int peak)
    {
        PdfDocument document = ImagePdf(JpegEntries(64, 64, colorSpace), ProgressiveJpeg(colorSpace));

        AssertExtractionNeeds(peak, document, images: 1);
    }

    [Fact]
    public void Extraction_Limits_A_Progressive_Image_To_What_Earlier_Images_Left()
    {
        // 4096 bytes of the first image, then 12288 to decode the second.
        byte[] jpeg = ProgressiveJpeg("DeviceGray");
        using var output = new MemoryStream();
        var writer = new PdfWriter(output);
        PdfIndirectReference pages = writer.Allocate();
        PdfIndirectReference WriteImage() => writer.WriteObject(new PdfStream(D([.. JpegEntries(64, 64, "DeviceGray")]), jpeg));
        PdfIndirectReference page = writer.WriteObject(D(
            ("Type", N("Page")),
            ("Parent", pages),
            ("MediaBox", A(I(0), I(0), I(100), I(100))),
            ("Resources", D(("XObject", D(("Im0", WriteImage()), ("Im1", WriteImage())))))));
        writer.WriteObject(pages, D(("Type", N("Pages")), ("Kids", A(page)), ("Count", I(1))));
        writer.Finish(writer.WriteObject(D(("Type", N("Catalog")), ("Pages", pages))));

        AssertExtractionNeeds(4096 + 12_288, PdfDocument.Open(output.ToArray()), images: 2);
    }

    [Fact]
    public void Extraction_Counts_The_Soft_Mask_While_Decoding_A_Progressive_Image()
    {
        PdfDocument document = ImagePdf(writer =>
        {
            PdfIndirectReference mask = writer.WriteObject(new PdfStream(D([.. ImageHeader(64, 64, N("DeviceGray"), 8)]), new byte[4096]));
            return writer.WriteObject(new PdfStream(D([.. JpegEntries(64, 64, "DeviceRGB"), ("SMask", mask)]), ProgressiveJpeg("DeviceRGB")));
        });

        AssertExtractionNeeds(4096 + 28_672, document, images: 1);
    }

    [Fact]
    public void AddJpegPage_Does_Not_Use_A_Cmyk_Files_Profile()
    {
        byte[] profile = IccTestProfiles.Cmyk();
        int length = profile.Length + 16;
        byte[] app2 = [0xFF, 0xE2, (byte)(length >> 8), (byte)length, .. "ICC_PROFILE\0"u8, 1, 1, .. profile];
        byte[] jpeg = JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(8, 8), false, extraSegments: [.. JpegTestWriter.Adobe(0), .. app2]);

        PdfImageXObject image = SingleImage(PdfDocument.Open(new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray()));

        Assert.IsType<PdfName>(image.ColorSpace);
        Assert.False(image.ToRasterImage().HasIccProfile);
    }

    [Fact]
    public void AddJpegPage_Rejects_A_Progressive_File_That_Starts_With_An_Ac_Scan()
    {
        byte[] jpeg = Encode(
            new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true }),
            Document.FromRaster(Pattern(16, 16, PixelFormat.Gray8)));
        int sos = JpegTestWriter.Segments(jpeg).First(s => s.Marker == 0xDA).Start;
        jpeg[sos + 7] = 1;
        jpeg[sos + 8] = 5;

        Assert.Throws<ImageCodecException>(() => new PdfDocumentBuilder().AddJpegPage(jpeg));
    }

    public static TheoryData<string, int, int, byte> MalformedFrameComponents => new()
    {
        // (case, component index, byte within its Ci/HiVi/Tq triple, value)
        { "duplicate component id", 1, 0, 1 },
        { "duplicate component id", 3, 0, 3 },
        { "quantization table id", 0, 2, 255 },
        { "quantization table id", 2, 2, 4 },
        { "sampling factors", 1, 1, 0x50 },
        { "sampling factors", 1, 1, 0x10 },
        { "sampling factors", 1, 1, 0x01 }, // horizontal factor 0
        { "sampling factors", 1, 1, 0x51 }, // horizontal factor above 4
        { "sampling factors", 1, 1, 0x15 }, // vertical factor above 4
    };

    [Theory]
    [MemberData(nameof(MalformedFrameComponents))]
    public void AddJpegPage_Rejects_What_The_Decoder_Rejects_In_The_Frame_Header(string message, int component, int field, byte value)
    {
        foreach (bool progressive in new[] { false, true })
        {
            byte[] jpeg = JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(16, 16), progressive, extraSegments: JpegTestWriter.Adobe(0));
            int sof = JpegTestWriter.Segments(jpeg).First(s => s.Marker is 0xC0 or 0xC1 or 0xC2).Start;
            Assert.NotEqual(value, jpeg[sof + 10 + (component * 3) + field]);
            jpeg[sof + 10 + (component * 3) + field] = value;

            // The decoder (and so extraction from the PDF) rejects it: the builder must not embed it.
            Assert.Contains(message, Assert.Throws<ImageCodecException>(() => DecodeJpeg(jpeg)).Message);
            Assert.Contains(message, Assert.Throws<ImageCodecException>(() => new PdfDocumentBuilder().AddJpegPage(jpeg)).Message);
        }
    }

    [Fact]
    public void A_Cmyk_Image_Is_Rendered_And_Converted()
    {
        // Inks of pure red (0, 255, 255, 0), stored inverted.
        byte[] stored = [255, 0, 0, 255];
        RasterImage[] planes = [.. stored.Select(v => JpegTestWriter.Plane(16, 16, (_, _) => v))];
        byte[] jpeg = JpegTestWriter.Merge(planes, progressive: true, extraSegments: JpegTestWriter.Adobe(0));
        byte[] pdf = new PdfDocumentBuilder().AddJpegPage(jpeg).ToArray();

        RasterImage page = Decode(new PdfCodec(), pdf).Pages[0].RenderToRaster();
        AssertColorNear(new RgbaColor(255, 0, 0), page.GetPixel(8, 8), 2);

        // JPEG -> PDF through the registry as well.
        RasterImage converted = Decode(new PdfCodec(), Convert(Registry(), jpeg, DocumentFormat.Pdf)).Pages[0].RenderToRaster();
        AssertColorNear(new RgbaColor(255, 0, 0), converted.GetPixel(8, 8), 2);
    }

    [Fact]
    public void The_Component_Count_Must_Match_The_Color_Space()
    {
        byte[] jpeg = JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(16, 16), progressive: false);

        Assert.Throws<PdfParseException>(() => Extract(JpegEntries(16, 16, "DeviceRGB"), jpeg));
    }

    private static void AssertExtractionNeeds(int totalBytes, PdfDocument document, int images)
    {
        ImageCodecException ex = Assert.Throws<ImageCodecException>(
            () => document.Pages[0].ExtractImages(new ImageDecodeLimits { MaxTotalPixelBytes = totalBytes - 1 }));
        Assert.True(ex.IsLimitExceeded);
        Assert.Contains("progressive", ex.Message);
        Assert.Equal(images, document.Pages[0].ExtractImages(new ImageDecodeLimits { MaxTotalPixelBytes = totalBytes }).Count);
    }

    /// <summary>A 64x64 progressive file without chroma subsampling.</summary>
    private static byte[] ProgressiveJpeg(string colorSpace)
    {
        if (colorSpace == "DeviceCMYK")
        {
            return JpegTestWriter.Merge(JpegTestWriter.SmoothPlanes(64, 64), progressive: true);
        }

        var codec = new JpegCodec(encoderOptions: new JpegEncoderOptions { Progressive = true, ChromaSubsampling = JpegChromaSubsampling.Yuv444 });
        return Encode(codec, Document.FromRaster(Pattern(64, 64, colorSpace == "DeviceGray" ? PixelFormat.Gray8 : PixelFormat.Rgb24)));
    }

    private static List<(string Key, PdfObject Value)> JpegEntries(int width, int height, string colorSpace) =>
        [.. ImageHeader(width, height, N(colorSpace), 8), ("Filter", N("DCTDecode"))];

    private static RasterImage DecodeJpeg(byte[] jpeg) => Decode(new JpegCodec(), jpeg).Pages[0].RenderToRaster();

    private static byte[] Interleave(RasterImage[] planes)
    {
        byte[] samples = new byte[planes[0].ReadOnlyData.Length * planes.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = planes[i % planes.Length].ReadOnlyData[i / planes.Length];
        }

        return samples;
    }

    private static void AssertPixelsNear(RasterImage expected, RasterImage actual)
    {
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                AssertColorNear(expected.GetPixel(x, y), actual.GetPixel(x, y), 3); // JPEG at quality 100
            }
        }
    }
}
